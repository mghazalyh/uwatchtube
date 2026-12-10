using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

public sealed class StorageService : IStorageService
{
    private readonly ILogger<StorageService> _logger;
    private readonly IStorageHealth _health;
    public string MediaRoot { get; }
    public string TempRoot { get; }

    public StorageService(IOptions<UWatchTubeOptions> options, IStorageHealth health, ILogger<StorageService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        var opts = options?.Value ?? throw new ArgumentNullException(nameof(options));
        // Never create the media root here. If the NAS mount is absent the
        // path may resolve to a plain directory on the boot disk; creating it
        // would silently redirect media writes to the wrong device.
        MediaRoot = Path.GetFullPath(opts.MediaRoot);
        TempRoot = Path.GetFullPath(opts.TempRoot);
        _logger.LogDebug("Storage roots: media {Media} temp {Temp}", MediaRoot, TempRoot);
    }

    public string ToAbsolute(string relativePath)
    {
        try
        {
            return StoragePaths.ToAbsolute(MediaRoot, relativePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve relative path {Rel}", relativePath);
            throw;
        }
    }

    public string VideoAbsolutePath(string storageKey, string youtubeVideoId, string fileName = "video.mp4")
    {
        var rel = StoragePaths.VideoRelativePath(storageKey, youtubeVideoId, fileName);
        return ToAbsolute(rel);
    }

    public async Task EnsureChannelDirectoryAsync(string storageKey, CancellationToken ct = default)
    {
        try
        {
            StoragePaths.SanitizeId(storageKey, nameof(storageKey));
            _health.EnsureWritable();
            var dir = Path.Combine(MediaRoot, storageKey);
            Directory.CreateDirectory(dir);
            await Task.CompletedTask;
        }
        catch (StorageUnavailableException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to ensure channel dir for {Key}", storageKey);
            throw;
        }
    }

    public async Task EnsureVideoDirectoryAsync(string storageKey, string youtubeVideoId, CancellationToken ct = default)
    {
        try
        {
            _health.EnsureWritable();
            var dir = Path.GetDirectoryName(VideoAbsolutePath(storageKey, youtubeVideoId))!;
            Directory.CreateDirectory(dir);
            await Task.CompletedTask;
        }
        catch (StorageUnavailableException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to ensure video dir {Key}/{Video}", storageKey, youtubeVideoId);
            throw;
        }
    }

    public async Task<string> NewTempFileAsync(string extension, CancellationToken ct = default)
    {
        try
        {
            _health.EnsureWritable();
            if (!extension.StartsWith('.')) extension = "." + extension;
            var name = $"{Guid.NewGuid():N}{extension}";
            Directory.CreateDirectory(TempRoot);
            var full = Path.Combine(TempRoot, name);
            await File.WriteAllBytesAsync(full, Array.Empty<byte>(), ct);
            return full;
        }
        catch (StorageUnavailableException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create temp file");
            throw;
        }
    }

    public async Task MoveTempToFinalAsync(string tempPath, string relativeFinalPath, CancellationToken ct = default)
    {
        try
        {
            // Re-validate at the finalize boundary: the mount may have dropped
            // while the download/transcode was running.
            _health.EnsureWritable();
            if (string.IsNullOrWhiteSpace(tempPath) || !File.Exists(tempPath))
                throw new FileNotFoundException("Temp file not found.", tempPath);
            var abs = ToAbsolute(relativeFinalPath);
            Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
            File.Move(tempPath, abs, overwrite: true);
            if (!File.Exists(abs))
                throw new IOException($"Final media file missing after move: {abs}");
            await Task.CompletedTask;
            _logger.LogInformation("Moved {Temp} to {Final}", tempPath, relativeFinalPath);
        }
        catch (StorageUnavailableException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Failed to move temp {Temp} to {Final}", tempPath, relativeFinalPath);
            _health.EnsureWritable();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to move temp {Temp} to {Final}", tempPath, relativeFinalPath);
            throw;
        }
    }

    public void EnsureWritable() => _health.EnsureWritable();

    public bool FinalExists(string relativePath)
    {
        try { return File.Exists(ToAbsolute(relativePath)); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Existence check failed for {Rel}", relativePath);
            return false;
        }
    }

    public async Task CleanupOldTempFilesAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        try
        {
            if (!Directory.Exists(TempRoot)) return;
            var now = DateTime.UtcNow;
            var cutoff = now - maxAge;
            // Live-capture fragments are recoverable media for ended streams,
            // not disposable temp files: keep them well beyond the ordinary
            // sweep (deleted only after 7 days without writes).
            var liveCutoff = now - TimeSpan.FromDays(7);
            foreach (var f in Directory.GetFiles(TempRoot))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(f);
                    bool live = info.Name.Contains("_live_", StringComparison.OrdinalIgnoreCase);
                    if ((live ? info.LastWriteTimeUtc < liveCutoff : info.LastWriteTimeUtc < cutoff))
                    {
                        File.Delete(f);
                        _logger.LogInformation("Deleted old temp file {File}", f);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete temp file {File}", f);
                }
            }
            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Temp cleanup failed");
            throw;
        }
    }
}

public sealed class SettingsService : ISettingsService
{
    private readonly UWatchTubeDbContext _db;
    private readonly ILogger<SettingsService> _logger;
    private readonly UWatchTubeOptions _defaults;

    public SettingsService(UWatchTubeDbContext db, IOptions<UWatchTubeOptions> defaults, ILogger<SettingsService> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _defaults = defaults?.Value ?? throw new ArgumentNullException(nameof(defaults));
    }

    public async Task<UWatchTubeOptions> GetAsync(CancellationToken ct = default)
    {
        try
        {
            var opts = new UWatchTubeOptions
            {
                YouTubeApiKey = _defaults.YouTubeApiKey,
                SqlServerConnectionString = _defaults.SqlServerConnectionString,
                DatabaseProvider = _defaults.DatabaseProvider,
                MediaRoot = _defaults.MediaRoot,
                TempRoot = _defaults.TempRoot,
                LogsRoot = _defaults.LogsRoot,
                YtDlpPath = _defaults.YtDlpPath,
                FfmpegPath = _defaults.FfmpegPath,
                FfprobePath = _defaults.FfprobePath,
                HttpPort = _defaults.HttpPort,
            };
            var rows = await _db.Settings.AsNoTracking().ToListAsync(ct);
            var map = rows.ToDictionary(r => r.Key, r => r.Value, StringComparer.OrdinalIgnoreCase);
            string? Get(string k) => map.TryGetValue(k, out var v) ? v : null;
            if (double.TryParse(Get("ScanIntervalHours"), out var v1)) opts.ScanIntervalHours = v1;
            else opts.ScanIntervalHours = _defaults.ScanIntervalHours;
            if (double.TryParse(Get("LiveMonitorIntervalMinutes"), out var v2)) opts.LiveMonitorIntervalMinutes = v2;
            else opts.LiveMonitorIntervalMinutes = _defaults.LiveMonitorIntervalMinutes;
            if (int.TryParse(Get("DownloadConcurrency"), out var v3)) opts.DownloadConcurrency = v3;
            else opts.DownloadConcurrency = _defaults.DownloadConcurrency;
            if (int.TryParse(Get("LiveRecordingConcurrency"), out var v4)) opts.LiveRecordingConcurrency = v4;
            else opts.LiveRecordingConcurrency = _defaults.LiveRecordingConcurrency;
            if (int.TryParse(Get("JobWorkerConcurrency"), out var v5)) opts.JobWorkerConcurrency = v5;
            else opts.JobWorkerConcurrency = _defaults.JobWorkerConcurrency;
            if (double.TryParse(Get("DuplicateThreshold"), out var v6)) opts.DuplicateThreshold = v6;
            else opts.DuplicateThreshold = _defaults.DuplicateThreshold;
            if (double.TryParse(Get("PossibleDuplicateThreshold"), out var v7)) opts.PossibleDuplicateThreshold = v7;
            else opts.PossibleDuplicateThreshold = _defaults.PossibleDuplicateThreshold;
            if (double.TryParse(Get("MarkWatchedPercentage"), out var v8)) opts.MarkWatchedPercentage = v8;
            else opts.MarkWatchedPercentage = _defaults.MarkWatchedPercentage;
            if (int.TryParse(Get("JobLogRetentionDays"), out var v9)) opts.JobLogRetentionDays = v9;
            else opts.JobLogRetentionDays = _defaults.JobLogRetentionDays;
            if (int.TryParse(Get("MediaRetentionDays"), out var mrd)) opts.MediaRetentionDays = mrd;
            else opts.MediaRetentionDays = _defaults.MediaRetentionDays;
            opts.MediaRetentionChannelIds = Get("MediaRetentionChannelIds") ?? _defaults.MediaRetentionChannelIds;
            if (bool.TryParse(Get("MediaRetentionDryRun"), out var mdr)) opts.MediaRetentionDryRun = mdr;
            else opts.MediaRetentionDryRun = _defaults.MediaRetentionDryRun;
            if (int.TryParse(Get("InitialBackfillCount"), out var v10)) opts.InitialBackfillCount = v10;
            else opts.InitialBackfillCount = _defaults.InitialBackfillCount;
            if (int.TryParse(Get("MinimumVideoDurationSeconds"), out var v11)) opts.MinimumVideoDurationSeconds = v11;
            else opts.MinimumVideoDurationSeconds = _defaults.MinimumVideoDurationSeconds;
            if (bool.TryParse(Get("YouTubeSyncEnabled"), out var yse)) opts.YouTubeSyncEnabled = yse;
            else opts.YouTubeSyncEnabled = _defaults.YouTubeSyncEnabled;
            opts.YouTubeCookiesFile = Get("YouTubeCookiesFile") ?? _defaults.YouTubeCookiesFile;
            if (int.TryParse(Get("YouTubeSyncIntervalSeconds"), out var ysi)) opts.YouTubeSyncIntervalSeconds = ysi;
            else opts.YouTubeSyncIntervalSeconds = _defaults.YouTubeSyncIntervalSeconds;
            // These toggles previously read only from config and were inert in
            // the UI; merging them makes the Settings page truthful.
            if (bool.TryParse(Get("WhisperEnabled"), out var we)) opts.WhisperEnabled = we;
            else opts.WhisperEnabled = _defaults.WhisperEnabled;
            opts.WhisperPath = Get("WhisperPath") ?? _defaults.WhisperPath;
            opts.WhisperModelPath = Get("WhisperModelPath") ?? _defaults.WhisperModelPath;
            opts.YoutubePoToken = Get("YoutubePoToken") ?? _defaults.YoutubePoToken;
            if (bool.TryParse(Get("AdSegmentsEnabled"), out var ase)) opts.AdSegmentsEnabled = ase;
            else opts.AdSegmentsEnabled = _defaults.AdSegmentsEnabled;
            if (bool.TryParse(Get("RecoFeedEnabled"), out var rfe)) opts.RecoFeedEnabled = rfe;
            else opts.RecoFeedEnabled = _defaults.RecoFeedEnabled;
            if (int.TryParse(Get("RecoMaxAgeDays"), out var rma)) opts.RecoMaxAgeDays = rma;
            else opts.RecoMaxAgeDays = _defaults.RecoMaxAgeDays;
            if (int.TryParse(Get("RecoFeedCacheMinutes"), out var rfc)) opts.RecoFeedCacheMinutes = rfc;
            else opts.RecoFeedCacheMinutes = _defaults.RecoFeedCacheMinutes;
            if (int.TryParse(Get("RecoFeedMaxItems"), out var rfm)) opts.RecoFeedMaxItems = rfm;
            else opts.RecoFeedMaxItems = _defaults.RecoFeedMaxItems;
            if (int.TryParse(Get("RecoFeedPages"), out var rfp)) opts.RecoFeedPages = rfp;
            else opts.RecoFeedPages = _defaults.RecoFeedPages;
            if (int.TryParse(Get("RecoImportCapPerDay"), out var ric)) opts.RecoImportCapPerDay = ric;
            else opts.RecoImportCapPerDay = _defaults.RecoImportCapPerDay;
            opts.RecoImportDayTimeZone = Get("RecoImportDayTimeZone") ?? _defaults.RecoImportDayTimeZone;
            if (int.TryParse(Get("RecoMinimumFreeDiskGb"), out var rmg)) opts.RecoMinimumFreeDiskGb = rmg;
            else opts.RecoMinimumFreeDiskGb = _defaults.RecoMinimumFreeDiskGb;
            return opts;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load settings; returning defaults");
            // Detached copy: callers must never be able to mutate the shared
            // defaults instance (it feeds the DbContext connection string).
            return _defaults.Clone();
        }
    }

    public async Task UpdateAsync(IDictionary<string, string?> values, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        try
        {
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "ScanIntervalHours","LiveMonitorIntervalMinutes","DownloadConcurrency","LiveRecordingConcurrency",
                "JobWorkerConcurrency","DuplicateThreshold","PossibleDuplicateThreshold","MarkWatchedPercentage",
                "JobLogRetentionDays","MediaRetentionDays","MediaRetentionChannelIds","MediaRetentionDryRun",
                "InitialBackfillCount","MinimumVideoDurationSeconds",
                "YouTubeSyncEnabled","YouTubeCookiesFile","YouTubeSyncIntervalSeconds",
                "WhisperEnabled","WhisperPath","WhisperModelPath","YoutubePoToken","AdSegmentsEnabled",
                "RecoFeedEnabled","RecoMaxAgeDays","RecoFeedCacheMinutes","RecoFeedMaxItems","RecoFeedPages",
                "RecoImportCapPerDay","RecoImportDayTimeZone","RecoMinimumFreeDiskGb"
            };
            foreach (var kv in values)
            {
                if (!allowed.Contains(kv.Key))
                {
                    _logger.LogWarning("Ignoring unknown setting {Key}", kv.Key);
                    continue;
                }
                var row = await _db.Settings.FirstOrDefaultAsync(s => s.Key == kv.Key, ct);
                if (row is null)
                    _db.Settings.Add(new ApplicationSetting { Key = kv.Key, Value = kv.Value, UpdatedAtUtc = DateTimeOffset.UtcNow });
                else
                {
                    row.Value = kv.Value;
                    row.UpdatedAtUtc = DateTimeOffset.UtcNow;
                }
            }
            await _db.SaveChangesAsync(ct);
            var merged = await GetAsync(ct);
            var errors = merged.Validate();
            if (errors.Count > 0)
                throw new InvalidOperationException("Invalid settings: " + string.Join("; ", errors));
            _logger.LogInformation("Settings updated ({Count} keys)", values.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update settings");
            throw;
        }
    }

    public async Task<string?> GetValueAsync(string key, CancellationToken ct = default)
    {
        var row = await _db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct);
        return row?.Value;
    }
}

public sealed class ToolDiscovery : IToolDiscovery
{
    private readonly UWatchTubeOptions _opts;
    private readonly ILogger<ToolDiscovery> _logger;

    public ToolDiscovery(IOptions<UWatchTubeOptions> opts, ILogger<ToolDiscovery> logger)
    {
        _opts = opts?.Value ?? throw new ArgumentNullException(nameof(opts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        YtDlp = new ToolStatus("yt-dlp", _opts.YtDlpPath, false, null);
        Ffmpeg = new ToolStatus("ffmpeg", _opts.FfmpegPath, false, null);
        Ffprobe = new ToolStatus("ffprobe", _opts.FfprobePath, false, null);
    }

    public ToolStatus YtDlp { get; private set; }
    public ToolStatus Ffmpeg { get; private set; }
    public ToolStatus Ffprobe { get; private set; }
    public DateTimeOffset? LastRefreshedAtUtc { get; private set; }
    public DateTimeOffset? LastRefreshAttemptAtUtc { get; private set; }
    public string? LastRefreshError { get; private set; }

    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            LastRefreshAttemptAtUtc = DateTimeOffset.UtcNow;
            var yt = await ProbeToolAsync("yt-dlp", _opts.YtDlpPath, "--version", ct);
            var ff = await ProbeToolAsync("ffmpeg", _opts.FfmpegPath, "-version", ct);
            var fp = await ProbeToolAsync("ffprobe", _opts.FfprobePath, "-version", ct);
            // Preserve last-known-good values if a probe transiently fails.
            if (yt.Found || !YtDlp.Found) YtDlp = yt;
            if (ff.Found || !Ffmpeg.Found) Ffmpeg = ff;
            if (fp.Found || !Ffprobe.Found) Ffprobe = fp;
            LastRefreshedAtUtc = DateTimeOffset.UtcNow;
            LastRefreshError = null;
        }
        catch (Exception ex)
        {
            LastRefreshError = ex.Message;
            _logger.LogWarning(ex, "Tool refresh failed");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task EnsureFreshAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        var last = LastRefreshedAtUtc;
        if (last is not null && DateTimeOffset.UtcNow - last.Value < maxAge) return;
        if (LastRefreshAttemptAtUtc is not null && DateTimeOffset.UtcNow - LastRefreshAttemptAtUtc.Value < TimeSpan.FromMinutes(2))
            return; // cooldown after a failure
        if (!await _refreshGate.WaitAsync(0, ct)) return; // another refresh in flight
        _refreshGate.Release();
        await RefreshAsync(ct);
    }

    private async Task<ToolStatus> ProbeToolAsync(string name, string configured, string versionArg, CancellationToken ct)
    {
        try
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", name + (OperatingSystem.IsWindows() ? ".exe" : "")));
            candidates.Add(name);
            foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var (found, version) = await TryGetVersionAsync(c, versionArg, ct);
                    if (found)
                    {
                        _logger.LogInformation("Tool {Name} found at {Path} version {Version}", name, c, version);
                        return new ToolStatus(name, c, true, version);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Tool probe failed for {Name} at {Path}", name, c);
                }
            }
            _logger.LogWarning("Tool {Name} not found", name);
            return new ToolStatus(name, configured, false, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tool discovery failed for {Name}", name);
            return new ToolStatus(name, configured, false, null);
        }
    }

    private static async Task<(bool, string?)> TryGetVersionAsync(string exe, string arg, CancellationToken ct)
    {
        try
        {
            using var proc = new System.Diagnostics.Process();
            proc.StartInfo.FileName = exe;
            proc.StartInfo.ArgumentList.Add(arg);
            proc.StartInfo.RedirectStandardOutput = true;
            proc.StartInfo.RedirectStandardError = true;
            proc.StartInfo.UseShellExecute = false;
            proc.StartInfo.CreateNoWindow = true;
            if (!proc.Start()) return (false, null);
            var outputTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errorTask = proc.StandardError.ReadToEndAsync(ct);
            var exited = await Task.Run(() => proc.WaitForExit(8000), ct);
            if (!exited) { try { proc.Kill(true); } catch { } return (false, null); }
            var output = (await outputTask + "\n" + await errorTask).Trim();
            if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(output)) return (false, null);
            var firstLine = output.Split('\n').FirstOrDefault()?.Trim();
            return (true, string.IsNullOrWhiteSpace(firstLine) ? "unknown" : (firstLine.Length > 256 ? firstLine[..256] : firstLine));
        }
        catch
        {
            return (false, null);
        }
    }
}
