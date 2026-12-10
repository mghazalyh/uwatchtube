using Microsoft.EntityFrameworkCore;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>Adopts an already-finalized MP4 into an existing video row without copying it.</summary>
public sealed class RecoveredVideoAdoptionService
{
    private const string PartialTitlePrefix = "[PARTIAL LIVE CAPTURE] ";
    private readonly UWatchTubeDbContext _db;
    private readonly IStorageService _storage;
    private readonly IFfmpegService _ffmpeg;
    private readonly IThumbnailService _thumbnails;
    private readonly IJobQueue _jobs;

    public RecoveredVideoAdoptionService(UWatchTubeDbContext db, IStorageService storage,
        IFfmpegService ffmpeg, IThumbnailService thumbnails, IJobQueue jobs)
        => (_db, _storage, _ffmpeg, _thumbnails, _jobs) = (db, storage, ffmpeg, thumbnails, jobs);

    public async Task<Video> AdoptCurrentPointPartialAsync(string youtubeVideoId, CancellationToken ct = default)
    {
        var video = await _db.Videos.Include(v => v.Channel)
            .SingleOrDefaultAsync(v => v.YouTubeVideoId == youtubeVideoId, ct)
            ?? throw new KeyNotFoundException($"Video {youtubeVideoId} was not found.");
        if (video.Channel is null) throw new InvalidOperationException("Video has no channel.");

        var relativePath = StoragePaths.VideoRelativePath(video.Channel.StorageKey, video.YouTubeVideoId);
        var absolutePath = _storage.ToAbsolute(relativePath);
        if (!File.Exists(absolutePath) || new FileInfo(absolutePath).Length == 0)
            throw new FileNotFoundException("Recovered media file is missing or empty.", absolutePath);

        var probe = await _ffmpeg.ProbeAsync(absolutePath, ct);
        if (!probe.Success || probe.DurationSeconds is null or <= 0
            || string.IsNullOrWhiteSpace(probe.VideoCodec) || string.IsNullOrWhiteSpace(probe.AudioCodec))
            throw new InvalidDataException($"Recovered media failed validation: {probe.Error ?? "video/audio streams and duration are required"}");

        var alreadyAdopted = video.IsDownloaded
            && video.ProcessingState == "Ready"
            && string.Equals(video.RelativeVideoPath, relativePath, StringComparison.Ordinal);
        if (alreadyAdopted) return video;

        var now = DateTimeOffset.UtcNow;
        video.Title = video.Title.StartsWith(PartialTitlePrefix, StringComparison.Ordinal)
            ? video.Title : PartialTitlePrefix + video.Title;
        video.VideoType = VideoType.Live;
        video.LiveStatus = "ended_partial_current_point";
        video.RelativeVideoPath = relativePath;
        video.IsDownloaded = true;
        video.DownloadedAtUtc ??= now;
        video.DownloadState = "Downloaded";
        video.ProcessingState = "ProcessingAssets";
        video.FileSizeBytes = new FileInfo(absolutePath).Length;
        video.DurationSeconds = (long)Math.Round(probe.DurationSeconds.Value);
        video.Width = probe.Width;
        video.Height = probe.Height;
        video.MimeType = "video/mp4";
        video.UpdatedAtUtc = now;
        await _db.SaveChangesAsync(ct);

        if (!await _db.Jobs.AnyAsync(j => j.VideoId == video.Id && j.Type == JobType.RecordLiveStream
                && j.Status == JobStatus.Succeeded && j.ProgressText != null
                && j.ProgressText.StartsWith("Recovered emergency capture:"), ct))
        {
            _db.Jobs.Add(new Job
            {
                Type = JobType.RecordLiveStream, Status = JobStatus.Succeeded,
                Priority = 0, DedupeKey = $"recovered-partial:{video.YouTubeVideoId}:{now:yyyyMMddHHmmss}",
                ChannelId = video.ChannelId, VideoId = video.Id, ProgressPercent = 100,
                ProgressText = $"Recovered emergency capture: current point, partial; {video.FileSizeBytes} bytes",
                AttemptCount = 1, MaxAttempts = 1, CreatedAtUtc = now, QueuedAtUtc = now,
                StartedAtUtc = now, CompletedAtUtc = now,
            });
            await _db.SaveChangesAsync(ct);
        }

        try { await _thumbnails.FetchAndStoreAsync(video.Id, "recovered-media", ct); }
        catch { /* Thumbnail is optional to media readiness; its own service records truthful failure state. */ }

        var captionDedupe = JobDedupeKeys.Captions(video.Id);
        if (!await _jobs.HasActiveJobAsync(captionDedupe, ct))
            await _jobs.EnqueueAsync(JobType.ProcessCaptions, 0, captionDedupe,
                video.ChannelId, video.Id, null, 3, ct);
        return video;
    }
}
