using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>
/// Idempotent thumbnail acquisition: validates existing files, otherwise fetches
/// from YouTube thumbnail variants (highest first with fallback), validates image
/// bytes, stores with the correct extension, and persists database state only
/// after the file is finalized. Never redownloads the video itself.
/// </summary>
public sealed class ThumbnailService : IThumbnailService
{
    private readonly UWatchTubeDbContext _db;
    private readonly HttpClient _http;
    private readonly IStorageService _storage;
    private readonly ILogger<ThumbnailService> _logger;

    public ThumbnailService(
        UWatchTubeDbContext db,
        HttpClient http,
        IStorageService storage,
        ILogger<ThumbnailService> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<ThumbnailResult> FetchAndStoreAsync(Guid videoId, string? jobId = null, CancellationToken ct = default)
    {
        var video = await _db.Videos.Include(v => v.Channel).FirstOrDefaultAsync(v => v.Id == videoId, ct)
            ?? throw new KeyNotFoundException($"Video {videoId} not found.");
        if (video.Channel is null) throw new InvalidOperationException("Video has no channel.");
        var now = DateTimeOffset.UtcNow;

        // 1. Reconcile: a valid image file already exists. Adopt it without downloading.
        async Task<ThumbnailResult?> TryAdoptAsync(string relativePath)
        {
            try
            {
                var abs = _storage.ToAbsolute(relativePath);
                if (!File.Exists(abs)) return null;
                var info = new FileInfo(abs);
                if (info.Length == 0) return null;
                if (!await IsValidImageFileAsync(abs, ct)) return null;
                bool alreadyCurrent = video.ThumbnailState == ThumbnailState.Available
                    && video.ThumbnailLastError is null
                    && string.Equals(video.RelativeThumbnailPath, relativePath, StringComparison.Ordinal);
                if (!alreadyCurrent)
                {
                    video.RelativeThumbnailPath = relativePath;
                    video.ThumbnailState = ThumbnailState.Available;
                    video.ThumbnailLastError = null;
                    video.ThumbnailUpdatedAtUtc = now;
                    video.UpdatedAtUtc = now;
                    await _db.SaveChangesAsync(ct);
                }
                var contentType = ThumbnailImages.ContentTypeForFileName(relativePath);
                _logger.LogInformation(
                    "Thumbnail already available for video {Video} ({YouTubeId}) path {Path} job {Job}",
                    video.Id, video.YouTubeVideoId, relativePath, jobId);
                return new ThumbnailResult(true, relativePath, contentType, info.Length, null, true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Thumbnail reconcile failed for video {Video} path {Path}; refetching", video.Id, relativePath);
                return null;
            }
        }

        if (!string.IsNullOrWhiteSpace(video.RelativeThumbnailPath))
        {
            var reconciled = await TryAdoptAsync(video.RelativeThumbnailPath);
            if (reconciled is not null) return reconciled;
            _logger.LogWarning(
                "Thumbnail file invalid for video {Video} ({YouTubeId}) path {Path} job {Job}; refetching",
                video.Id, video.YouTubeVideoId, video.RelativeThumbnailPath, jobId);
        }
        else
        {
            // DB path is null but a file from a previous run may exist at the
            // conventional location (e.g. orphaned by a crash between file
            // finalization and DB persistence). Adopt it instead of refetching.
            foreach (var ext in new[] { ".jpg", ".png", ".webp", ".avif" })
            {
                var legacy = ext == ".jpg"
                    ? StoragePaths.ThumbnailRelativePath(video.Channel.StorageKey, video.YouTubeVideoId)
                    : StoragePaths.ThumbnailRelativePathForExtension(video.Channel.StorageKey, video.YouTubeVideoId, ext);
                var adopted = await TryAdoptAsync(legacy);
                if (adopted is not null) return adopted;
            }
        }

        video.ThumbnailState = ThumbnailState.Processing;
        await _db.SaveChangesAsync(ct);

        // 2. Fetch candidates highest-first with fallback on permanent 404s.
        var candidates = ThumbnailImages.CandidatesFor(video.YouTubeVideoId);
        string? lastError = null;
        bool sawNotFound = false;
        bool sawTransient = false;
        foreach (var url in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    sawNotFound = true;
                    lastError = $"404 for variant {VariantName(url)}";
                    continue;
                }
                if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    // Variant not available for this video; try next.
                    sawNotFound = true;
                    lastError = $"403 for variant {VariantName(url)}";
                    continue;
                }
                if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500)
                {
                    sawTransient = true;
                    lastError = $"Transient {(int)resp.StatusCode} for variant {VariantName(url)}";
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }
                resp.EnsureSuccessStatusCode();
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length == 0)
                {
                    lastError = $"Empty body for variant {VariantName(url)}";
                    continue;
                }
                var detected = ThumbnailImages.DetectImageInfo(bytes);
                if (detected is null)
                {
                    lastError = $"Unrecognized image content for variant {VariantName(url)} ({bytes.Length} bytes)";
                    continue;
                }
                var ext = detected.Value.Extension;
                var contentType = detected.Value.ContentType;
                var rel = ext == ".jpg"
                    ? StoragePaths.ThumbnailRelativePath(video.Channel.StorageKey, video.YouTubeVideoId)
                    : StoragePaths.ThumbnailRelativePathForExtension(video.Channel.StorageKey, video.YouTubeVideoId, ext);
                await _storage.EnsureVideoDirectoryAsync(video.Channel.StorageKey, video.YouTubeVideoId, ct);
                var tempPath = Path.Combine(_storage.TempRoot, $"{video.YouTubeVideoId}_{Guid.NewGuid():N}.thumb{ext}");
                _storage.EnsureWritable();
                Directory.CreateDirectory(_storage.TempRoot);
                await File.WriteAllBytesAsync(tempPath, bytes, ct);
                var abs = _storage.ToAbsolute(rel);
                _storage.EnsureWritable();
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                File.Move(tempPath, abs, true);
                var size = new FileInfo(abs).Length;

                video.RelativeThumbnailPath = rel;
                video.ThumbnailState = ThumbnailState.Available;
                video.ThumbnailLastError = null;
                video.ThumbnailUpdatedAtUtc = now;
                video.UpdatedAtUtc = now;
                await _db.SaveChangesAsync(ct);
                var uri = new Uri(url);
                _logger.LogInformation(
                    "Thumbnail stored for video {Video} ({YouTubeId}) channel {Channel} from {Host}{Path} to {Rel} ({Bytes} bytes, {ContentType}) job {Job}",
                    video.Id, video.YouTubeVideoId, video.ChannelId, uri.Host, uri.AbsolutePath, rel, size, contentType, jobId);
                return new ThumbnailResult(true, rel, contentType, size, null, false);
            }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException ex)
            {
                sawTransient = true;
                lastError = $"HTTP error for variant {VariantName(url)}: {Trim(ex.Message, 200)}";
                _logger.LogWarning(ex, "Thumbnail candidate failed for video {Video} url {Url} job {Job}", video.Id, SafeUrl(url), jobId);
            }
            catch (Exception ex)
            {
                lastError = $"Processing error for variant {VariantName(url)}: {Trim(ex.Message, 200)}";
                _logger.LogWarning(ex, "Thumbnail candidate error for video {Video} url {Url} job {Job}", video.Id, SafeUrl(url), jobId);
            }
        }

        // 3. All candidates exhausted: record truthful state. Missing (all 404/403)
        // is permanent and must not retry forever; other failures should retry.
        var missing = sawNotFound && !sawTransient;
        video.ThumbnailState = missing ? ThumbnailState.Missing : ThumbnailState.Failed;
        video.ThumbnailLastError = Trim(lastError ?? "All thumbnail variants failed.", 1024);
        video.ThumbnailUpdatedAtUtc = now;
        video.UpdatedAtUtc = now;
        await _db.SaveChangesAsync(ct);
        _logger.LogWarning(
            "Thumbnail {Outcome} for video {Video} ({YouTubeId}) job {Job}: {Error}",
            missing ? "missing" : "failed", video.Id, video.YouTubeVideoId, jobId, video.ThumbnailLastError);
        if (missing)
            return new ThumbnailResult(false, video.RelativeThumbnailPath, null, null, video.ThumbnailLastError, false);
        throw new InvalidOperationException(video.ThumbnailLastError);
    }

    private static string VariantName(string url)
    {
        try { return new Uri(url).Segments.Last().Trim('/'); }
        catch { return url; }
    }

    private static string SafeUrl(string url)
    {
        try { var u = new Uri(url); return $"{u.Host}{u.AbsolutePath}"; }
        catch { return url; }
    }

    private static string Trim(string s, int max)
        => string.IsNullOrEmpty(s) ? s : (s.Length <= max ? s : s[..max]);

    private static async Task<bool> IsValidImageFileAsync(string abs, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(abs);
            if (!info.Exists || info.Length == 0 || info.Length > 20_000_000) return false;
            var bytes = await File.ReadAllBytesAsync(abs, ct);
            return ThumbnailImages.IsValidImageBytes(bytes);
        }
        catch { return false; }
    }
}
