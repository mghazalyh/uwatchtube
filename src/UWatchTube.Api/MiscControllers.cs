using Microsoft.AspNetCore.Mvc;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using UWatchTube.Api.Dtos;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.Api.Controllers;

[ApiController]
[Route("api/v1/jobs")]
public sealed class JobsController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly IJobQueue _queue;
    private readonly ILogger<JobsController> _logger;

    public JobsController(UWatchTubeDbContext db, IJobQueue queue, ILogger<JobsController> logger)
    {
        _db = db; _queue = queue; _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<JobDto>>> List(
        [FromQuery] string? status = null, [FromQuery] string? type = null,
        [FromQuery] Guid? channelId = null, [FromQuery] Guid? videoId = null,
        [FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 30, CancellationToken ct = default)
    {
        try
        {
            page = Math.Clamp(page, 1, 1000);
            pageSize = Math.Clamp(pageSize, 1, 100);
            if (_db.Database.IsSqlServer())
            {
                // Production path: everything server-side, newest first.
                IQueryable<Job> q = _db.Jobs.AsNoTracking();
                if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<JobStatus>(status, true, out var st))
                    q = q.Where(j => j.Status == st);
                if (!string.IsNullOrWhiteSpace(type) && Enum.TryParse<JobType>(type, true, out var ty))
                    q = q.Where(j => j.Type == ty);
                if (channelId.HasValue) q = q.Where(j => j.ChannelId == channelId.Value);
                if (videoId.HasValue) q = q.Where(j => j.VideoId == videoId.Value);
                if (from.HasValue) q = q.Where(j => j.CreatedAtUtc >= from.Value);
                if (to.HasValue) q = q.Where(j => j.CreatedAtUtc <= to.Value);
                var total = await q.LongCountAsync(ct);
                var items = await q.OrderByDescending(j => j.CreatedAtUtc)
                    .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
                var titles = await ResolveTitlesAsync(items, ct);
                return Ok(new PagedResult<JobDto>(items.Select(j => ToDto(j, titles)).ToList(), page, pageSize, total));
            }
            // Sqlite/test path: equality filters server-side; dates and
            // ordering in memory (Sqlite cannot order DateTimeOffset).
            IQueryable<Job> lite = _db.Jobs.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<JobStatus>(status, true, out var st2))
                lite = lite.Where(j => j.Status == st2);
            if (!string.IsNullOrWhiteSpace(type) && Enum.TryParse<JobType>(type, true, out var ty2))
                lite = lite.Where(j => j.Type == ty2);
            if (channelId.HasValue) lite = lite.Where(j => j.ChannelId == channelId.Value);
            if (videoId.HasValue) lite = lite.Where(j => j.VideoId == videoId.Value);
            var rows = await lite.ToListAsync(ct);
            IEnumerable<Job> filtered = rows;
            if (from.HasValue) filtered = filtered.Where(j => j.CreatedAtUtc >= from.Value);
            if (to.HasValue) filtered = filtered.Where(j => j.CreatedAtUtc <= to.Value);
            filtered = filtered.OrderByDescending(j => j.CreatedAtUtc);
            var list = filtered.ToList();
            var total2 = (long)list.Count;
            var page2 = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            var titles2 = await ResolveTitlesAsync(page2, ct);
            return Ok(new PagedResult<JobDto>(page2.Select(j => ToDto(j, titles2)).ToList(), page, pageSize, total2));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job list failed");
            throw;
        }
    }

    /// <summary>True job table totals (the list endpoint pages). Used to spot
    /// queue floods: thousands of active downloads for one video means a
    /// re-enqueue loop is starving real work.</summary>
    [HttpGet("stats")]
    public async Task<ActionResult<object>> JobStats(CancellationToken ct)
    {
        try
        {
            var rows = await _db.Jobs.AsNoTracking()
                .Select(j => new { j.Type, j.Status, j.VideoId }).ToListAsync(ct);
            var byStatus = rows.GroupBy(r => r.Status.ToString())
                .ToDictionary(g => g.Key, g => (long)g.Count());
            var activeDownloads = rows
                .Where(r => r.Type == JobType.DownloadVideo &&
                    (r.Status == JobStatus.Queued || r.Status == JobStatus.Running || r.Status == JobStatus.RetryWaiting))
                .ToList();
            var topVideos = activeDownloads
                .Where(r => r.VideoId.HasValue)
                .GroupBy(r => r.VideoId!.Value)
                .OrderByDescending(g => g.Count())
                .Take(10)
                .Select(g => new { videoId = g.Key, activeJobs = g.Count() })
                .ToList();
            return Ok(new
            {
                total = (long)rows.Count,
                byStatus,
                activeDownloads = (long)activeDownloads.Count,
                topVideosByActiveJobs = topVideos,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job stats failed");
            throw;
        }
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<JobDto>> Get(Guid id, CancellationToken ct)
    {
        var j = await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (j is null) throw new KeyNotFoundException($"Job {id} not found.");
        var titles = await ResolveTitlesAsync(new[] { j }, ct);
        return Ok(ToDto(j, titles));
    }

    [HttpGet("{id:guid}/logs")]
    public async Task<ActionResult<IReadOnlyList<JobLogDto>>> Logs(Guid id, CancellationToken ct)
    {
        var exists = await _db.Jobs.AnyAsync(j => j.Id == id, ct);
        if (!exists) throw new KeyNotFoundException($"Job {id} not found.");
        var logs = (await _db.JobLogs.AsNoTracking().Where(l => l.JobId == id).Take(500).ToListAsync(ct)).OrderBy(l => l.TimestampUtc).ToList();
        return Ok(logs.Select(l => new JobLogDto(l.Id, l.TimestampUtc, l.Level, l.Message, l.DataJson)).ToList());
    }

    [HttpPost("{id:guid}/cancel")]
    public async Task<ActionResult<JobDto>> Cancel(Guid id, CancellationToken ct)
    {
        try
        {
            await _queue.RequestCancelAsync(id, ct);
            var j = await _db.Jobs.AsNoTracking().FirstAsync(x => x.Id == id, ct);
            // If still queued, mark canceled immediately.
            if (j.Status == JobStatus.Queued || j.Status == JobStatus.RetryWaiting)
            {
                var tracked = await _db.Jobs.FirstAsync(x => x.Id == id, ct);
                tracked.Status = JobStatus.Canceled;
                tracked.ProgressText = "Canceled";
                tracked.CompletedAtUtc = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                j = tracked;
            }
            var titles = await ResolveTitlesAsync(new[] { j }, ct);
            return Ok(ToDto(j, titles));
        }
        catch (KeyNotFoundException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cancel job failed {Id}", id);
            throw;
        }
    }

    [HttpPost("{id:guid}/retry")]
    public async Task<ActionResult<object>> Retry(Guid id, CancellationToken ct)
    {
        var j = await _db.Jobs.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (j is null) throw new KeyNotFoundException($"Job {id} not found.");
        if (j.Status != JobStatus.Failed && j.Status != JobStatus.Canceled && j.Status != JobStatus.Interrupted)
            throw new InvalidOperationException($"Only failed/canceled/interrupted jobs can be retried (current: {j.Status}).");
        var newId = await _queue.EnqueueAsync(j.Type, j.Priority, null, j.ChannelId, j.VideoId, j.PayloadJson, j.MaxAttempts, ct);
        _logger.LogInformation("Retried job {Old} as {New}", id, newId);
        return Accepted(new { jobId = newId });
    }

    private static readonly JobStatus[] TerminalStatuses =
        [JobStatus.Succeeded, JobStatus.Failed, JobStatus.Canceled, JobStatus.Interrupted];

    /// <summary>Deletes finished job history (and their logs via cascade). Never touches active jobs.</summary>
    [HttpDelete]
    public async Task<ActionResult<object>> Clear(
        [FromQuery] string? status = null, [FromQuery] DateTimeOffset? before = null, CancellationToken ct = default)
    {
        try
        {
            var wanted = TerminalStatuses;
            if (!string.IsNullOrWhiteSpace(status))
            {
                var parts = status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var parsed = new List<JobStatus>();
                foreach (var p in parts)
                {
                    if (!Enum.TryParse<JobStatus>(p, true, out var st))
                        throw new ArgumentException($"Unknown job status '{p}'.");
                    if (!TerminalStatuses.Contains(st))
                        throw new ArgumentException($"Refusing to clear non-terminal status '{st}'. Only finished jobs can be cleared.");
                    parsed.Add(st);
                }
                if (parsed.Count == 0) throw new ArgumentException("No valid statuses provided.");
                wanted = parsed.ToArray();
            }
            var q = _db.Jobs.Where(j => wanted.Contains(j.Status));
            // Portable in-memory date filter (Sqlite cannot compare DateTimeOffset server-side).
            var candidates = await q.Take(5000).ToListAsync(ct);
            if (before.HasValue)
                candidates = candidates.Where(j => j.CreatedAtUtc < before.Value).ToList();
            if (candidates.Count > 0)
            {
                _db.Jobs.RemoveRange(candidates);
                await _db.SaveChangesAsync(ct);
            }
            _logger.LogInformation("Cleared {Count} finished jobs (status={Status})", candidates.Count, status ?? "terminal");
            return Ok(new { deleted = candidates.Count });
        }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            _logger.LogError(ex, "Clear jobs failed");
            throw;
        }
    }

    private static JobDto ToDto(Job j, (Dictionary<Guid, string> Videos, Dictionary<Guid, string> Channels)? titles = null)
    {
        string? videoTitle = null;
        string? channelName = null;
        if (j.VideoId.HasValue && titles?.Videos.TryGetValue(j.VideoId.Value, out var vt) == true)
            videoTitle = vt;
        var channelId = j.ChannelId;
        if (channelId.HasValue && titles?.Channels.TryGetValue(channelId.Value, out var cn) == true)
            channelName = cn;
        return new(j.Id, j.Type.ToString(), j.Status.ToString(), j.Priority, j.DedupeKey,
            j.ChannelId, j.VideoId, videoTitle, channelName, j.ProgressPercent, j.ProgressText, j.AttemptCount, j.MaxAttempts,
            j.NextAttemptAtUtc, j.CancellationRequested, j.CreatedAtUtc, j.QueuedAtUtc, j.StartedAtUtc,
            j.CompletedAtUtc, j.HeartbeatAtUtc, j.WorkerInstance, j.LastError);
    }

    private sealed record VideoTitleRow(Guid Id, string Title, Guid ChannelId);

    private async Task<(Dictionary<Guid, string> Videos, Dictionary<Guid, string> Channels)> ResolveTitlesAsync(IEnumerable<Job> jobs, CancellationToken ct)
    {
        try
        {
            var videoIds = jobs.Where(j => j.VideoId.HasValue).Select(j => j.VideoId!.Value).Distinct().ToList();
            var channelIds = jobs.Where(j => j.ChannelId.HasValue).Select(j => j.ChannelId!.Value).Distinct().ToList();
            var videoRows = videoIds.Count == 0
                ? new List<VideoTitleRow>()
                : (await _db.Videos.AsNoTracking().Where(v => videoIds.Contains(v.Id)).Select(v => new { v.Id, v.Title, v.ChannelId }).ToListAsync(ct))
                    .Select(v => new VideoTitleRow(v.Id, v.Title, v.ChannelId)).ToList();
            var videos = videoRows.ToDictionary(v => v.Id, v => v.Title);
            foreach (var v in videoRows)
            {
                if (!channelIds.Contains(v.ChannelId)) channelIds.Add(v.ChannelId);
            }
            var channels = channelIds.Count == 0
                ? new Dictionary<Guid, string>()
                : await _db.Channels.AsNoTracking().Where(c => channelIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
            return (videos, channels);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve job titles; returning without them");
            return (new Dictionary<Guid, string>(), new Dictionary<Guid, string>());
        }
    }
}

[ApiController]
[Route("api/v1/dashboard")]
public sealed class DashboardController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly IStorageService _storage;
    private readonly ISettingsService _settings;
    private readonly ILogger<DashboardController> _logger;

    public DashboardController(UWatchTubeDbContext db, IStorageService storage, ISettingsService settings, ILogger<DashboardController> logger)
    {
        _db = db; _storage = storage; _settings = settings; _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<DashboardDto>> Get(CancellationToken ct)
    {
        try
        {
            var totalChannels = await _db.Channels.CountAsync(ct);
            var enabled = await _db.Channels.CountAsync(c => c.IsEnabled, ct);
            var totalVideos = await _db.Videos.LongCountAsync(ct);
            var downloaded = await _db.Videos.LongCountAsync(v => v.IsDownloaded, ct);
            var dups = await _db.Videos.LongCountAsync(v => v.IsDuplicate, ct);
            var possible = await _db.Videos.LongCountAsync(v => v.DuplicateState == DuplicateState.PossibleDuplicate, ct);
            var watched = await _db.PlaybackProgress.LongCountAsync(p => p.IsCompleted, ct);
            // Unwatched matches the Library "unwatched" filter semantics:
            // downloaded AND not completed AND not a duplicate AND passing the
            // minimum-duration policy.
            var completedVideoIds = await _db.PlaybackProgress.AsNoTracking()
                .Where(p => p.IsCompleted).Select(p => p.VideoId).ToListAsync(ct);
            var completedSet = new HashSet<Guid>(completedVideoIds);
            var durOpts = await _settings.GetAsync(ct);
            var minDuration = durOpts.MinimumVideoDurationSeconds;
            var unwatchedCandidates = await _db.Videos.AsNoTracking()
                .Where(v => v.IsDownloaded && !v.IsDuplicate).ToListAsync(ct);
            var unwatched = unwatchedCandidates
                .Count(v => !completedSet.Contains(v.Id)
                    && DurationPolicy.IsListEligible(v.DurationSeconds, minDuration, LiveCaptureProjector.IsLive(v), v.IsPartialCapture));
            var activeDl = await _db.Jobs.CountAsync(j => j.Type == JobType.DownloadVideo && (j.Status == JobStatus.Running || j.Status == JobStatus.Queued), ct);
            var activeLive = await _db.Jobs.CountAsync(j => j.Type == JobType.RecordLiveStream && (j.Status == JobStatus.Running || j.Status == JobStatus.Queued), ct);
            var failed = await _db.Jobs.CountAsync(j => j.Status == JobStatus.Failed, ct);
            // Portable across SqlServer/Sqlite: Sqlite cannot translate DateTimeOffset aggregates/orderings server-side.
            var scanTimes = await _db.Channels.AsNoTracking().Select(c => new { c.LastSuccessfulScanAtUtc, c.LastScanAtUtc }).ToListAsync(ct);
            DateTimeOffset? lastScan = scanTimes.Count == 0 ? null : scanTimes.Max(x => x.LastSuccessfulScanAtUtc);
            var opts = await _settings.GetAsync(ct);
            DateTimeOffset? nextScan = null;
            DateTimeOffset? oldest = scanTimes.Count == 0 ? null : scanTimes.Min(x => x.LastScanAtUtc);
            if (oldest.HasValue) nextScan = oldest.Value + opts.ScanInterval;
            else if (totalChannels > 0) nextScan = DateTimeOffset.UtcNow;
            long bytes = 0;
            try
            {
                if (Directory.Exists(_storage.MediaRoot))
                    bytes = Directory.GetFiles(_storage.MediaRoot, "*", SearchOption.AllDirectories).Select(f => { try { return new FileInfo(f).Length; } catch { return 0L; } }).Sum();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Storage size calc failed"); }
            long? free = null;
            try
            {
                free = DiskSpaceHelper.GetAvailableBytes(_storage.MediaRoot);
            }
            catch { }
            return Ok(new DashboardDto(totalChannels, enabled, totalVideos, downloaded, unwatched, watched, dups, possible, activeDl, activeLive, failed, lastScan, nextScan, bytes, free));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dashboard failed");
            throw;
        }
    }
}

[ApiController]
[Route("api/v1/settings")]
public sealed class SettingsController : ControllerBase
{
    private readonly ISettingsService _settings;
    private readonly ILogger<SettingsController> _logger;

    public SettingsController(ISettingsService settings, ILogger<SettingsController> logger)
    {
        _settings = settings; _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<UWatchTube.Domain.UWatchTubeOptions>> Get(CancellationToken ct)
    {
        try
        {
            // Mask on a detached copy: GetAsync may hand back the shared
            // defaults instance when the database read fails, and writing the
            // "***configured***" mask into it would permanently poison the
            // process-wide SQL connection string.
            var opts = (await _settings.GetAsync(ct)).Clone();
            // Never return secrets.
            opts.YouTubeApiKey = string.IsNullOrWhiteSpace(opts.YouTubeApiKey) ? string.Empty : "***configured***";
            opts.SqlServerConnectionString = string.IsNullOrWhiteSpace(opts.SqlServerConnectionString) ? string.Empty : "***configured***";
            return Ok(opts);
        }
        catch (Exception ex) { _logger.LogError(ex, "Get settings failed"); throw; }
    }

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] Dictionary<string, string?> values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);
        try
        {
            // Strip masked secrets if echoed back.
            values.Remove("YouTubeApiKey");
            values.Remove("SqlServerConnectionString");
            values.Remove("youTubeApiKey");
            values.Remove("sqlServerConnectionString");
            await _settings.UpdateAsync(values, ct);
            return NoContent();
        }
        catch (Exception ex) { _logger.LogError(ex, "Update settings failed"); throw; }
    }
}

[ApiController]
public sealed class DiagnosticsController : ControllerBase
{
    private readonly UWatchTubeDbContext _db;
    private readonly IStorageService _storage;
    private readonly IToolDiscovery _tools;
    private readonly ISettingsService _settings;
    private readonly IJobQueue _jobs;
    private readonly ILogger<DiagnosticsController> _logger;
    private readonly ScanSchedulerService _scheduler;
    private readonly IAdSegmentDetector _ads;
    private readonly IDuplicateDetector _duplicates;
    private readonly IStorageHealth _storageHealth;
    private readonly StorageRecoveryVerifier _verifier;
    private readonly MediaAvailabilityCache _mediaCache;
    private readonly IOptions<UWatchTubeOptions> _opts;
    private readonly IYouTubeQuotaService _quota;
    private static DateTimeOffset _lastRecoverRequest = DateTimeOffset.MinValue;
    private static DateTimeOffset _lastAlertTest = DateTimeOffset.MinValue;
    private static long _generation;

    public DiagnosticsController(UWatchTubeDbContext db, IStorageService storage, IToolDiscovery tools, ISettingsService settings, IJobQueue jobs, ScanSchedulerService scheduler, IAdSegmentDetector ads, IDuplicateDetector duplicates, IStorageHealth storageHealth, StorageRecoveryVerifier verifier, MediaAvailabilityCache mediaCache, IOptions<UWatchTubeOptions> opts, IYouTubeQuotaService quota, ILogger<DiagnosticsController> logger)
    {
        _db = db; _storage = storage; _tools = tools; _settings = settings; _jobs = jobs; _scheduler = scheduler; _ads = ads; _duplicates = duplicates; _storageHealth = storageHealth; _verifier = verifier; _mediaCache = mediaCache; _opts = opts; _quota = quota; _logger = logger;
    }

    /// <summary>macOS service persistence at a glance: the four user-domain
    /// LaunchAgents, the public tunnel URL, NAS reachability, and how many
    /// server copies are alive (more than one means the old double-daemon
    /// problem is back).</summary>
    [HttpGet("api/v1/diagnostics/services")]
    public async Task<ActionResult<object>> ServiceStatus(CancellationToken ct)
    {
        try
        {
            var labels = new[] { "com.uwatchtube.server", "com.uwatchtube.zrok", "com.uwatchtube.nas-mount", "com.uwatchtube.watchdog" };
            string listOutput;
            try
            {
                listOutput = await RunProcessAsync("/bin/launchctl", ct, "list");
            }
            catch (Exception ex)
            {
                // launchctl only exists on macOS. Keep the endpoint valid (and
                // the four labels listed as not loaded) elsewhere — CI runs the
                // suite on Linux.
                _logger.LogInformation(ex, "launchctl unavailable; reporting services as not loaded");
                listOutput = string.Empty;
            }
            var list = listOutput.Split('\n').ToList();
            var rows = labels.Select(label =>
            {
                var line = list.FirstOrDefault(l => l.EndsWith("\t" + label, StringComparison.Ordinal));
                if (line is null) return new { label, loaded = false, pid = (int?)null, state = "not loaded" };
                var parts = line.Split('\t');
                int? pid = parts.Length > 0 && int.TryParse(parts[0], out var p) && p > 0 ? p : null;
                return new { label, loaded = true, pid, state = pid.HasValue ? "running" : "loaded" };
            }).ToList();
            int serverCopies;
            try
            {
                // Count directly: shelling out to pgrep depends on the launchd
                // PATH and process-name rules; the runtime API does not.
                serverCopies = System.Diagnostics.Process.GetProcessesByName("UWatchTube.Api").Length;
            }
            catch { serverCopies = -1; }
            string? tunnelUrl = null;
            try
            {
                var appRoot = AppContext.BaseDirectory;
                var f = Path.Combine(appRoot, "data", "zrok-url.txt");
                if (System.IO.File.Exists(f)) tunnelUrl = (await System.IO.File.ReadAllTextAsync(f, ct)).Trim();
            }
            catch { }
            bool mediaOk;
            try
            {
                // The library lives on the mounted media volume (a local image),
                // not on the old NAS; report whether it is actually listable.
                mediaOk = Directory.Exists(_storage.MediaRoot)
                          && Directory.EnumerateFileSystemEntries(_storage.MediaRoot).Any();
            }
            catch { mediaOk = false; }
            return Ok(new
            {
                services = rows,
                serverCopies,
                tunnelUrl,
                mediaBrowsable = mediaOk,
                checkedAtUtc = DateTimeOffset.UtcNow,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Service status failed");
            throw;
        }
    }

    private static async Task<string> RunProcessAsync(string file, CancellationToken ct, params string[] args)
    {
        // Non-zero exits surface as empty output here by design (service
        // probing): callers interpret absence, e.g. pgrep exit 1 = no match.
        var (_, stdout, _) = await UWatchTube.Infrastructure.ProcessRunner.RunCaptureAsync(file, args, ct);
        return stdout;
    }

    [HttpGet("api/v1/health")]
    public async Task<ActionResult<object>> Health(CancellationToken ct)    {
        try
        {
            var ok = await _db.Database.CanConnectAsync(ct);
            return Ok(new { status = ok ? "healthy" : "unhealthy", time = DateTimeOffset.UtcNow });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Health check failed");
            return StatusCode(503, new { status = "unhealthy", time = DateTimeOffset.UtcNow });
        }
    }

    [HttpGet("api/v1/diagnostics")]
    public async Task<ActionResult<DiagnosticsDto>> Diagnostics(CancellationToken ct)
    {
        try
        {
            // Never spawn external tool processes or call Google on a
            // diagnostics request. Cached quota state only.
            _ = _tools.EnsureFreshAsync(TimeSpan.FromMinutes(10), CancellationToken.None);
            _quota.RequestRefresh();
            bool dbOk = false;
            string? dbInfo = null;
            string provider = _db.Database.ProviderName ?? "unknown";
            string? dbServer = null;
            string? dbName = null;
            try
            {
                dbOk = await _db.Database.CanConnectAsync(ct);
                var connStr = _db.Database.GetConnectionString();
                if (!string.IsNullOrWhiteSpace(connStr))
                {
                    try
                    {
                        var builder = new SqlConnectionStringBuilder(connStr);
                        dbServer = builder.DataSource;
                        dbName = builder.InitialCatalog;
                    }
                    catch { }
                }
                dbInfo = provider + (dbServer is not null ? $" server={dbServer}" : string.Empty) + (dbName is not null ? $" database={dbName}" : string.Empty);
            }
            catch (Exception ex) { dbInfo = provider + " " + ex.Message; }
            // Never probe writability by writing into the path: if the NAS is
            // unmounted that path is the boot disk. Trust the verified state.
            var storageHealth = _storageHealth.Refresh(force: true);
            bool writable = storageHealth.IsWritable;
            long? free = storageHealth.FreeDiskBytes;
            if (free is null && !storageHealth.IsNetworkMount
                && !_storage.MediaRoot.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase))
            {
                // Local/dev roots only. Never report boot-disk capacity as NAS capacity.
                try { free = DiskSpaceHelper.GetAvailableBytes(_storage.MediaRoot); }
                catch { }
            }
            var running = (await _db.Jobs.AsNoTracking().Where(j => j.Status == JobStatus.Running).Take(20).ToListAsync(ct)).OrderByDescending(j => j.StartedAtUtc).ToList();
            var runningDtos = await MapJobsWithTitlesAsync(running, ct);
            var opts = await _settings.GetAsync(ct);
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
            // Counts come from the background cache: never stat every file over
            // SMB inside a diagnostics request.
            int mediaMissing = writable ? _mediaCache.MediaMissing : 0;
            int thumbMissing = _mediaCache.HasValue ? _mediaCache.ThumbnailMissing : 0;
            int thumbFailed = _mediaCache.HasValue ? _mediaCache.ThumbnailFailed : 0;
            int requiringRepair = thumbMissing + thumbFailed + mediaMissing;
            long downloadedCount = await _db.Videos.LongCountAsync(v => v.IsDownloaded, ct);
            long unavailableDueToStorage = writable ? 0 : downloadedCount;
            long availableCount = writable ? Math.Max(0, downloadedCount - mediaMissing) : 0;
            int pausedStorage = await _db.Jobs.CountAsync(j => j.Status == JobStatus.RetryWaiting
                && j.LastError != null && j.LastError.StartsWith("media_root_unavailable"), ct);
            var runningDownloads = running.Count(j => j.Type == JobType.DownloadVideo);
            var runningLive = running.Count(j => j.Type == JobType.RecordLiveStream);
            string schedulerStatus = _scheduler.LastTickAtUtc is null ? "starting" : "running";
            return Ok(new DiagnosticsDto(version, dbOk, dbInfo, _storage.MediaRoot, writable, free,
                _tools.YtDlp.Found, _tools.YtDlp.Version, _tools.Ffmpeg.Found, _tools.Ffmpeg.Version,
                _tools.Ffprobe.Found, _tools.Ffprobe.Version, schedulerStatus, _scheduler.LastTickAtUtc,
                opts.JobWorkerConcurrency, runningDtos,
                !string.IsNullOrWhiteSpace(opts.YouTubeApiKey),
                mediaMissing, thumbMissing, thumbFailed, requiringRepair,
                provider, dbServer, dbName, _scheduler.NextTickAtUtc,
                opts.DownloadConcurrency, opts.LiveRecordingConcurrency,
                runningDownloads, runningLive,
                storageHealth.State.ToString(), storageHealth.Reason,
                storageHealth.IsNetworkMount, storageHealth.IsWritable,
                storageHealth.IdentityVerified,
                storageHealth.IsNetworkMount, storageHealth.SentinelOk, storageHealth.IsWritable,
                storageHealth.SmbPortReachable, storageHealth.FreeDiskBytes,
                storageHealth.LastSuccessfulMountAt, storageHealth.LastMountAttemptAt,
                storageHealth.MountAttemptCount, storageHealth.LastMountError, storageHealth.NextRetryAt,
                downloadedCount, availableCount, unavailableDueToStorage,
                storageHealth.StrayLocalEntries, pausedStorage,
                _storageHealth.Verification.Verified, _storageHealth.Verification.VerifiedAtUtc,
                _storageHealth.Verification.LastStreamOk, _storageHealth.Verification.LastError,
                _storageHealth.Verification.LastStreamAtUtc,
                storageHealth.State == StorageState.Degraded ? storageHealth.Reason : null,
                _quota.GetSnapshot().ToDto()));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Diagnostics failed");
            throw;
        }
    }

    [HttpPost("api/v1/diagnostics/verify-library")]
    public async Task<ActionResult<object>> VerifyLibrary(CancellationToken ct)
    {
        const string dedupe = "verify-library";
        if (await _jobs.HasActiveJobAsync(dedupe, ct))
        {
            var active = await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.DedupeKey == dedupe
                && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting), ct);
            _logger.LogInformation("VerifyLibrary already queued/running");
            return Ok(new { jobId = active?.Id, status = active?.Status.ToString(), queued = false, message = "Verify library already queued or running." });
        }
        var jobId = await _jobs.EnqueueAsync(JobType.VerifyLibrary, 10, dedupe, null, null, null, 3, ct);
        _logger.LogInformation("VerifyLibrary queued job {Job}", jobId);
        return Accepted(new { jobId, queued = true });
    }

    /// <summary>Queue the channel-scoped media-retention sweep. Honors
    /// MediaRetentionDryRun, so this is safe to run for a preview.</summary>
    [HttpPost("api/v1/diagnostics/media-retention")]
    public async Task<ActionResult<object>> MediaRetention(CancellationToken ct)
    {
        var jobId = await _jobs.EnqueueAsync(JobType.CleanupMedia, -20,
            JobDedupeKeys.MediaRetention(DateTimeOffset.UtcNow), null, null, null, 2, ct);
        _logger.LogInformation("MediaRetention queued job {Job}", jobId);
        return Accepted(new { jobId, queued = true });
    }

    /// <summary>Storage audit: NAS files with no DB row (orphans), video dirs
    /// holding unexpected extra files (partials/fragments/dupes), and large
    /// temp leftovers. Read-only; deletion is an explicit separate call.</summary>
    [HttpGet("api/v1/diagnostics/storage-audit")]
    public async Task<ActionResult<StorageAuditDto>> StorageAudit(CancellationToken ct)
    {
        try
        {
            const int cap = 20000;
            bool truncated = false;
            var videos = await _db.Videos.AsNoTracking()
                .Select(v => new { v.Id, v.YouTubeVideoId, v.Title, v.RelativeVideoPath, v.RelativeThumbnailPath })
                .ToListAsync(ct);
            var captionRels = await _db.Captions.AsNoTracking()
                .Where(c => c.RelativePath != null).Select(c => c.RelativePath!).ToListAsync(ct);
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in videos)
            {
                if (!string.IsNullOrWhiteSpace(v.RelativeVideoPath)) referenced.Add(NormRel(v.RelativeVideoPath));
                if (!string.IsNullOrWhiteSpace(v.RelativeThumbnailPath)) referenced.Add(NormRel(v.RelativeThumbnailPath));
            }
            foreach (var c in captionRels) referenced.Add(NormRel(c));
            string? VideoFileName(string? rel) => rel is null ? null : rel.Replace('\\', '/').Split('/').LastOrDefault();

            var orphans = new List<StorageFileDto>();
            var byDir = new Dictionary<string, List<StorageFileDto>>(StringComparer.OrdinalIgnoreCase);
            var videoDirs = new HashSet<string>(videos
                .Where(v => !string.IsNullOrWhiteSpace(v.RelativeVideoPath) && v.RelativeVideoPath!.Contains('/'))
                .Select(v => NormRel(v.RelativeVideoPath!)[..NormRel(v.RelativeVideoPath!).LastIndexOf('/')]),
                StringComparer.OrdinalIgnoreCase);
            // The temp root may nest inside the media root: audit it separately
            // (tempLeftovers), not as media orphans.
            string? tempPrefix = null;
            try
            {
                var tmp = _storage.TempRoot;
                if (!string.IsNullOrWhiteSpace(tmp) && Directory.Exists(tmp))
                {
                    var relTmp = NormRel(Path.GetRelativePath(_storage.MediaRoot, Path.GetFullPath(tmp)));
                    if (!relTmp.StartsWith("..")) tempPrefix = relTmp.Trim('/') + "/";
                }
            }
            catch { }
            if (Directory.Exists(_storage.MediaRoot))
            {
                int seen = 0;
                foreach (var abs in Directory.EnumerateFiles(_storage.MediaRoot, "*", SearchOption.AllDirectories))
                {
                    if (seen++ >= cap) { truncated = true; break; }
                    ct.ThrowIfCancellationRequested();
                    FileInfo info;
                    try { info = new FileInfo(abs); }
                    catch { continue; }
                    var rel = NormRel(Path.GetRelativePath(_storage.MediaRoot, abs));
                    if (tempPrefix is not null && rel.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsDotPath(rel)) continue; // out-of-band dirs (.emergency-live): never auto-flag
                    var dto = new StorageFileDto(rel, info.Exists ? info.Length : 0, info.Exists ? info.LastWriteTimeUtc : null);
                    if (!referenced.Contains(rel) && !IsHiddenSubtitle(rel, videoDirs)) orphans.Add(dto);
                    var dir = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
                    if (!byDir.TryGetValue(dir, out var list)) byDir[dir] = list = new List<StorageFileDto>();
                    list.Add(dto);
                }
            }
            var videoByDir = videos
                .Where(v => !string.IsNullOrWhiteSpace(v.RelativeVideoPath) && v.RelativeVideoPath!.Contains('/'))
                .GroupBy(v => NormRel(v.RelativeVideoPath!)[..NormRel(v.RelativeVideoPath!).LastIndexOf('/')])
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var multi = new List<MultiFileVideoDto>();
            foreach (var (dir, files) in byDir)
            {
                var segs = dir.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segs.Length != 2) continue;
                if (!videoByDir.TryGetValue(dir, out var v)) continue;
                var expectedVideo = VideoFileName(v.RelativeVideoPath);
                var expectedThumb = VideoFileName(v.RelativeThumbnailPath);
                var extras = files.Where(f =>
                {
                    var name = f.RelativePath[(f.RelativePath.LastIndexOf('/') + 1)..];
                    if (expectedVideo is not null && name.Equals(expectedVideo, StringComparison.OrdinalIgnoreCase)) return false;
                    if (expectedThumb is not null && name.Equals(expectedThumb, StringComparison.OrdinalIgnoreCase)) return false;
                    if (name.StartsWith("thumbnail.", StringComparison.OrdinalIgnoreCase)) return false;
                    // Subtitle files under either naming convention.
                    if (name.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)) return false;
                    if (name.Equals("metadata.json", StringComparison.OrdinalIgnoreCase)) return false;
                    return true;
                }).ToList();
                if (extras.Count > 0)
                    multi.Add(new MultiFileVideoDto(v.Id, v.YouTubeVideoId, v.Title, extras));
            }
            var tempLeftovers = new List<StorageFileDto>();
            try
            {
                var tempRoot = _storage.TempRoot;
                if (!string.IsNullOrWhiteSpace(tempRoot) && Directory.Exists(tempRoot))
                {
                    foreach (var abs in Directory.EnumerateFiles(tempRoot, "*", SearchOption.TopDirectoryOnly).Take(500))
                    {
                        FileInfo info;
                        try { info = new FileInfo(abs); }
                        catch { continue; }
                        if (!info.Exists) continue;
                        if (info.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                            || info.Name.EndsWith(".part-Frag", StringComparison.OrdinalIgnoreCase)
                            || info.Length >= 50L * 1024 * 1024)
                            tempLeftovers.Add(new StorageFileDto(info.Name, info.Length, info.LastWriteTimeUtc));
                        if (tempLeftovers.Count >= 200) break;
                    }
                    tempLeftovers = tempLeftovers.OrderByDescending(f => f.SizeBytes).ToList();
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Temp audit failed"); }
            orphans = orphans.OrderByDescending(f => f.SizeBytes).Take(1000).ToList();
            return Ok(new StorageAuditDto(orphans, multi, tempLeftovers, truncated));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Storage audit failed");
            throw;
        }
    }

    private static string NormRel(string rel) => rel.Replace('\\', '/').Trim('/');

    private static bool IsDotPath(string rel)
        => rel.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s.StartsWith('.'));

    /// <summary>Legacy subtitle files ({id}.en.vtt) live beside their video
    /// but are not path-referenced by the DB row. They belong there, so they
    /// are neither orphans nor extras.</summary>
    private static bool IsHiddenSubtitle(string rel, HashSet<string> videoDirs)
    {
        if (!rel.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase)
            && !rel.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)) return false;
        var dir = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
        return videoDirs.Contains(dir);
    }

    /// <summary>Deletes ONE file under the media root (never directories).
    /// Traversal outside the root is refused. Use for orphans/partials.</summary>
    [HttpPost("api/v1/diagnostics/storage/delete")]
    public async Task<ActionResult<object>> DeleteStorageFile([FromBody] DeleteStorageFileRequest req, CancellationToken ct)    {
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.RelativePath)) throw new ArgumentException("RelativePath is required.");
        string abs;
        try { abs = _storage.ToAbsolute(req.RelativePath.Trim()); }
        catch (Exception ex) { throw new ArgumentException("Invalid path.", ex); }
        if (!System.IO.File.Exists(abs)) throw new KeyNotFoundException("File not found.");
        try { System.IO.File.Delete(abs); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Storage delete failed for {Path}", abs);
            throw new InvalidOperationException("Delete failed (see logs).");
        }
        // Prune newly-emptied parents, never above the media root.
        try
        {
            var root = Path.GetFullPath(_storage.MediaRoot);
            var dir = Path.GetDirectoryName(abs);
            for (int i = 0; i < 3 && !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir); i++)
            {
                if (!dir.StartsWith(root, StringComparison.OrdinalIgnoreCase)) break;
                if (Directory.EnumerateFileSystemEntries(dir).Any()) break;
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }
        await Task.CompletedTask;
        _logger.LogInformation("Storage file deleted {Rel}", req.RelativePath);
        return Ok(new { deleted = true });
    }

    /// <summary>Library-wide duplicate-content audit over caption MinHash
    /// signatures — unlike the ingest-time checker (same channel only), this
    /// compares every captioned video against every other, so the same spoken
    /// content re-uploaded on another channel is found too. Read-only; run it
    /// yourself from the Duplicates page. Bounded (2000 videos, top 200 pairs).</summary>
    [HttpGet("api/v1/diagnostics/duplicates")]
    public async Task<ActionResult<DuplicatesAuditDto>> DuplicatesAudit(
        [FromQuery] double? minScore = null, [FromQuery] Guid? channelId = null,
        [FromQuery] bool crossChannelOnly = false,
        [FromQuery] bool includeWatched = false,
        CancellationToken ct = default)
    {
        try
        {
            var settings = await _settings.GetAsync(ct);
            // Same scoring as automatic detection (MinHash + drift-tolerant
            // trigram + duration corroboration). Reuploads captured from
            // different caption sources score ~0.66, so the default floor
            // matches that reality; an explicit minScore still filters.
            double floor = minScore is double m && m > 0 && m <= 1
                ? m
                : Math.Min(0.5, settings.PossibleDuplicateThreshold);
            const int cap = 2000;
            var rows = await _db.Captions.AsNoTracking()
                .Include(c => c.Video).ThenInclude(v => v!.Channel)
                .Where(c => c.Video != null && c.MinHashSignature != null && c.WordCount > 0
                    && c.NormalizedText != null
                    && (!channelId.HasValue || c.Video!.ChannelId == channelId.Value))
                .OrderBy(c => c.VideoId)
                .Take(cap + 1).ToListAsync(ct);
            bool truncated = rows.Count > cap;
            var items = rows.Take(cap)
                .Where(c => !string.IsNullOrWhiteSpace(c.MinHashSignature))
                .Select(c => new
                {
                    c.VideoId,
                    Sig = UWatchTube.Domain.MinHash.Decode(c.MinHashSignature),
                    c.WordCount,
                    Text = c.NormalizedText!,
                    Video = c.Video!,
                })
                .Where(x => x.Sig.Length == UWatchTube.Domain.MinHash.DefaultComponents && x.Video is not null)
                .ToList();
            var gramCache = new Dictionary<Guid, HashSet<string>>();
            // Watched = resolved. A pair where BOTH copies are watched is
            // tucked away by default (you already dealt with it).
            var watchedIds = new HashSet<Guid>(await _db.PlaybackProgress.AsNoTracking()
                .Where(p => p.IsCompleted)
                .Select(p => p.VideoId).ToListAsync(ct));
            HashSet<string> GramsOf(Guid id, string text)
            {
                if (!gramCache.TryGetValue(id, out var g))
                {
                    g = UWatchTube.Domain.DuplicateSimilarity.WordGrams(text);
                    gramCache[id] = g;
                }
                return g;
            }
            var pairs = new List<DuplicatePairDto>();
            long compared = 0;
            for (int i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                for (int j = i + 1; j < items.Count; j++)
                {
                    var a = items[i];
                    var b = items[j];
                    bool sameChannel = a.Video.ChannelId == b.Video.ChannelId;
                    if (crossChannelOnly && sameChannel) continue;
                    var durRatio = UWatchTube.Domain.DuplicateSimilarity.DurationRatio(
                        a.Video.DurationSeconds, b.Video.DurationSeconds);
                    if (!UWatchTube.Domain.MinHash.LengthCandidate(a.WordCount, b.WordCount)
                        && durRatio < UWatchTube.Domain.DuplicateSimilarity.DurationPrefilter)
                        continue;
                    compared++;
                    double minHash = UWatchTube.Domain.MinHash.Similarity(a.Sig, b.Sig);
                    // Trigram work only where duration could corroborate.
                    double trigram = 0;
                    if (durRatio >= UWatchTube.Domain.DuplicateSimilarity.DurationPossible)
                        trigram = UWatchTube.Domain.DuplicateSimilarity.Jaccard(
                            GramsOf(a.VideoId, a.Text), GramsOf(b.VideoId, b.Text));
                    var verdict = UWatchTube.Domain.DuplicateSimilarity.Decide(minHash, trigram, durRatio,
                        settings.DuplicateThreshold, settings.PossibleDuplicateThreshold);
                    if (verdict.State == UWatchTube.Domain.DuplicateState.Unique) continue;
                    if (verdict.Score < floor) continue;
                    bool aWatched = watchedIds.Contains(a.VideoId);
                    bool bWatched = watchedIds.Contains(b.VideoId);
                    // Both copies watched = resolved; hidden unless asked for.
                    if (!includeWatched && aWatched && bWatched) continue;
                    DuplicateSideDto Side(UWatchTube.Domain.Video v, bool watched) => new(v.Id, v.YouTubeVideoId,
                        v.Title ?? v.YouTubeVideoId, v.Channel?.Name ?? string.Empty, v.ChannelId,
                        v.DurationSeconds, v.PublishedAtUtc, watched);
                    pairs.Add(new DuplicatePairDto(Side(a.Video, aWatched), Side(b.Video, bWatched),
                        Math.Round(verdict.Score, 4), sameChannel, verdict.State.ToString()));
                }
            }
            var top = pairs.OrderByDescending(p => p.Score).Take(200).ToList();
            long totalVideos = await _db.Videos.AsNoTracking().LongCountAsync(ct);
            _logger.LogInformation("Duplicates audit: {Scanned} videos, {Compared} pairs, {Found} above {Floor}",
                items.Count, compared, pairs.Count, floor);
            return Ok(new DuplicatesAuditDto(top, items.Count, compared, floor,
                settings.DuplicateThreshold, settings.PossibleDuplicateThreshold, truncated || pairs.Count > 200, totalVideos));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Duplicates audit failed");
            throw;
        }
    }
    /// <summary>Manual caption backfill: enqueues ProcessCaptions for downloaded,
    /// non-partial videos with no caption rows (spaced ≥7 days per video).
    /// Bounded per call; the 6-hour cleanup tops up automatically.</summary>
    [HttpPost("api/v1/diagnostics/captions/backfill")]
    public async Task<ActionResult<object>> BackfillCaptions([FromQuery] int max = 50, CancellationToken ct = default)    {
        try
        {
            max = Math.Clamp(max, 1, 200);
            int queued = await UWatchTube.Infrastructure.JobDispatcher.BackfillMissingCaptionsAsync(
                _db, _jobs, _logger, max, ct);
            return Accepted(new { queued });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Caption backfill failed");
            throw;
        }
    }

    /// <summary>Backlog mirror of watched videos to YouTube, oldest first,
    /// paced by the worker throttle. Bounded per call. Refuses politely when
    /// sync is disabled or the cookies file is missing.</summary>
    [HttpPost("api/v1/diagnostics/youtube-sync/backfill")]
    public async Task<ActionResult<object>> BackfillYouTubeSync([FromQuery] int max = 50, CancellationToken ct = default)
    {
        try
        {
            max = Math.Clamp(max, 1, 200);
            var opts = await _settings.GetAsync(ct);
            if (!opts.YouTubeSyncEnabled)
                return Ok(new { queued = 0, message = "YouTube sync is off. Enable YouTubeSyncEnabled in Settings first." });
            var cookies = Path.IsPathRooted(opts.YouTubeCookiesFile)
                ? opts.YouTubeCookiesFile
                : Path.Combine(AppContext.BaseDirectory, opts.YouTubeCookiesFile);
            if (!System.IO.File.Exists(cookies))
                return Ok(new { queued = 0, message = $"Cookies file not found at {cookies}. Export cookies.txt from a logged-in YouTube session." });
            // Skip videos already queued/running/retrying so one call can
            // advance through the whole backlog instead of re-selecting the
            // same occupied head.
            var busyIds = new HashSet<Guid>((await _db.Jobs.AsNoTracking()
                .Where(j => j.Type == UWatchTube.Domain.JobType.SyncWatchedToYouTube
                    && (j.Status == UWatchTube.Domain.JobStatus.Queued
                        || j.Status == UWatchTube.Domain.JobStatus.Running
                        || j.Status == UWatchTube.Domain.JobStatus.RetryWaiting))
                .Where(j => j.VideoId != null)
                .Select(j => j.VideoId!.Value)
                .ToListAsync(ct)));
            var pending = (await _db.PlaybackProgress.AsNoTracking()
                .Where(p => p.IsCompleted && p.YouTubeSyncedAtUtc == null)
                .OrderBy(p => p.CompletedAtUtc ?? p.UpdatedAtUtc)
                .Select(p => new { p.VideoId })
                .ToListAsync(ct))
                .Where(p => !busyIds.Contains(p.VideoId))
                .Take(max)
                .ToList();
            int queued = 0;
            foreach (var row in pending)
            {
                ct.ThrowIfCancellationRequested();
                var dedupe = UWatchTube.Domain.JobDedupeKeys.YouTubeSync(row.VideoId);
                await _jobs.EnqueueAsync(UWatchTube.Domain.JobType.SyncWatchedToYouTube, -10,
                    dedupe, null, row.VideoId, null, 3, ct);
                queued++;
            }
            long remaining = await _db.PlaybackProgress.AsNoTracking()
                .LongCountAsync(p => p.IsCompleted && p.YouTubeSyncedAtUtc == null, ct);
            _logger.LogInformation("YouTube sync backfill queued {Queued}, remaining {Remaining}", queued, remaining);
            return Accepted(new { queued, remaining });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "YouTube sync backfill failed");
            throw;
        }
    }

    /// <summary>Duplicate recompute: re-runs same-channel duplicate scoring
    /// over existing captions with the improved cross-source tolerance
    /// (trigram + duration corroboration). Bounded per call.</summary>
    [HttpPost("api/v1/diagnostics/duplicates/recompute")]
    public async Task<ActionResult<object>> RecomputeDuplicates([FromQuery] int max = 100, CancellationToken ct = default)
    {
        try
        {
            max = Math.Clamp(max, 1, 500);
            int changed = await _duplicates.RecomputeStatesAsync(max, ct);
            return Accepted(new { scanned = max, changed });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Duplicate recompute failed");
            throw;
        }
    }

    /// <summary>Ad-segment backfill: runs repeat-read detection over    /// downloaded captioned videos that have no segments yet. Bounded per
    /// call; detection is pure local matching (seconds per video).</summary>
    [HttpPost("api/v1/diagnostics/ads/backfill")]
    public async Task<ActionResult<object>> BackfillAdSegments([FromQuery] int max = 50, CancellationToken ct = default)
    {
        try
        {
            max = Math.Clamp(max, 1, 200);
            var withSegments = new HashSet<Guid>(await _db.AdSegments.AsNoTracking()
                .Select(s => s.VideoId).Distinct().Take(5000).ToListAsync(ct));
            var ids = (await _db.Videos.AsNoTracking()
                .Where(v => v.IsDownloaded && !v.IsPartialCapture && v.HasCaptions)
                .Select(v => v.Id).ToListAsync(ct))
                .Where(id => !withSegments.Contains(id))
                .Take(max)
                .ToList();
            int scanned = 0, withAds = 0;
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                scanned++;
                try { withAds += await _ads.DetectAndStoreAsync(id, ct) > 0 ? 1 : 0; }
                catch (Exception ex) { _logger.LogWarning(ex, "Ad backfill failed for video {Id}", id); }
            }
            return Accepted(new { scanned, withAds });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ad backfill failed");
            throw;
        }
    }

    /// <summary>Enqueues lossless faststart repairs (moov-first remux, no
    /// re-encode) for downloaded videos whose files lack faststart. Bounded
    /// to 100 per call; already-faststart and missing files are skipped.</summary>
    [HttpPost("api/v1/diagnostics/storage/faststart")]
    public async Task<ActionResult<object>> RepairFaststart(CancellationToken ct)
    {
        try
        {
            var videos = await _db.Videos.AsNoTracking()
                .Where(v => v.IsDownloaded && v.RelativeVideoPath != null)
                .Select(v => new { v.Id, v.ChannelId, v.YouTubeVideoId, v.RelativeVideoPath })
                .ToListAsync(ct);
            int queued = 0, skipped = 0;
            foreach (var v in videos)
            {
                ct.ThrowIfCancellationRequested();
                string abs;
                try { abs = _storage.ToAbsolute(v.RelativeVideoPath!); }
                catch { skipped++; continue; }
                bool needsRepair;
                try { needsRepair = System.IO.File.Exists(abs) && !UWatchTube.Infrastructure.FfmpegService.IsFastStart(abs); }
                catch { skipped++; continue; }
                if (!needsRepair) continue;
                var dedupe = UWatchTube.Domain.JobDedupeKeys.RepairFaststart(v.Id);
                try
                {
                    if (await _jobs.HasActiveJobAsync(dedupe, ct)) { skipped++; continue; }
                    await _jobs.EnqueueAsync(JobType.RepairFaststart, 10, dedupe, v.ChannelId, v.Id, null, 3, ct);
                    queued++;
                    if (queued >= 100) break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Faststart enqueue failed for video {Video}", v.YouTubeVideoId);
                    skipped++;
                }
            }
            _logger.LogInformation("Faststart repair queued {Queued} (skipped {Skipped})", queued, skipped);
            return Accepted(new { queued, skipped });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Faststart repair enqueue failed");
            throw;
        }
    }

    private async Task<IReadOnlyList<JobDto>> MapJobsWithTitlesAsync(IReadOnlyList<Job> jobs, CancellationToken ct)
    {
        try
        {
            var videoIds = jobs.Where(j => j.VideoId.HasValue).Select(j => j.VideoId!.Value).Distinct().ToList();
            var channelIds = jobs.Where(j => j.ChannelId.HasValue).Select(j => j.ChannelId!.Value).Distinct().ToList();
            var videos = videoIds.Count == 0
                ? new Dictionary<Guid, string>()
                : await _db.Videos.AsNoTracking().Where(v => videoIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.Title, ct);
            var channels = channelIds.Count == 0
                ? new Dictionary<Guid, string>()
                : await _db.Channels.AsNoTracking().Where(c => channelIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
            return jobs.Select(j => new JobDto(j.Id, j.Type.ToString(), j.Status.ToString(), j.Priority, j.DedupeKey,
                j.ChannelId, j.VideoId,
                j.VideoId.HasValue && videos.TryGetValue(j.VideoId.Value, out var vt) ? vt : null,
                j.ChannelId.HasValue && channels.TryGetValue(j.ChannelId.Value, out var cn) ? cn : null,
                j.ProgressPercent, j.ProgressText, j.AttemptCount, j.MaxAttempts,
                j.NextAttemptAtUtc, j.CancellationRequested, j.CreatedAtUtc, j.QueuedAtUtc, j.StartedAtUtc,
                j.CompletedAtUtc, j.HeartbeatAtUtc, j.WorkerInstance, j.LastError)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve running job titles");
            return jobs.Select(j => new JobDto(j.Id, j.Type.ToString(), j.Status.ToString(), j.Priority, j.DedupeKey,
                j.ChannelId, j.VideoId, null, null, j.ProgressPercent, j.ProgressText, j.AttemptCount, j.MaxAttempts,
                j.NextAttemptAtUtc, j.CancellationRequested, j.CreatedAtUtc, j.QueuedAtUtc, j.StartedAtUtc,
                j.CompletedAtUtc, j.HeartbeatAtUtc, j.WorkerInstance, j.LastError)).ToList();
        }
    }

    // ---- Fast, cached diagnostics (never spawn tools or scan the NAS) ----

    [HttpGet("api/v1/diagnostics/fast")]
    public async Task<ActionResult<object>> Fast(CancellationToken ct)
    {
        _quota.RequestRefresh();
        var started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        bool dbOk = false;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            try { dbOk = await _db.Database.CanConnectAsync(cts.Token); } catch { }
        }
        var snap = _storageHealth.Snapshot;
        var ver = _storageHealth.Verification;
        var counts = await _db.Jobs.AsNoTracking()
            .GroupBy(j => j.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        int Count(JobStatus s) => counts.FirstOrDefault(c => c.Status == s)?.Count ?? 0;
        int paused = await _db.Jobs.CountAsync(j => j.Status == JobStatus.RetryWaiting
            && j.LastError != null && j.LastError.StartsWith("media_root_unavailable"), ct);
        long gen = Interlocked.Increment(ref _generation);
        return Ok(new
        {
            generatedAt = DateTimeOffset.UtcNow,
            generation = gen,
            backend = new
            {
                status = dbOk ? "healthy" : "degraded",
                databaseAvailable = dbOk,
                uptimeSeconds = (long)Math.Max(0, (DateTimeOffset.UtcNow - started).TotalSeconds),
                version = "1.1"
            },
            storage = new
            {
                state = snap.State.ToString(),
                verified = ver.Verified,
                mountHealthy = snap.State == StorageState.Healthy,
                degraded = snap.State == StorageState.Degraded,
                reason = snap.Reason,
                snapshotAgeSeconds = Math.Max(0, (long)(DateTimeOffset.UtcNow - snap.CheckedAt).TotalSeconds),
                isStale = DateTimeOffset.UtcNow - snap.CheckedAt > TimeSpan.FromSeconds(30)
            },
            workers = new
            {
                running = Count(JobStatus.Running),
                queued = Count(JobStatus.Queued),
                pausedStorageJobs = paused
            },
            scheduler = new
            {
                enabled = true,
                status = _scheduler.LastTickAtUtc is null ? "starting" : "running",
                lastTick = _scheduler.LastTickAtUtc
            },
            tools = new
            {
                lastRefreshedAt = _tools.LastRefreshedAtUtc,
                lastRefreshAttemptAt = _tools.LastRefreshAttemptAtUtc,
                lastError = _tools.LastRefreshError,
                versions = new
                {
                    ytDlp = _tools.YtDlp.Found ? _tools.YtDlp.Version : null,
                    ffmpeg = _tools.Ffmpeg.Found ? _tools.Ffmpeg.Version : null,
                    ffprobe = _tools.Ffprobe.Found ? _tools.Ffprobe.Version : null
                }
            },
            youTubeQuota = _quota.GetSnapshot().ToDto()
        });
    }

    /// <summary>Google-reported YouTube Data API quota for the current Pacific
    /// quota day. Cached only; a background refresh is requested, and this
    /// endpoint never waits on Google.</summary>
    [HttpGet("api/v1/diagnostics/youtube-quota")]
    public ActionResult<YouTubeQuotaDto> YouTubeQuota()
    {
        _quota.RequestRefresh();
        return Ok(_quota.GetSnapshot().ToDto());
    }

    [HttpGet("api/v1/diagnostics/storage")]
    public async Task<ActionResult<object>> StorageDiagnostics(CancellationToken ct)
    {
        var snap = _storageHealth.Snapshot;
        var ver = _storageHealth.Verification;
        long downloaded = await _db.Videos.LongCountAsync(v => v.IsDownloaded, ct);
        int paused = await _db.Jobs.CountAsync(j => j.Status == JobStatus.RetryWaiting
            && j.LastError != null && j.LastError.StartsWith("media_root_unavailable"), ct);
        bool writable = snap.IsWritable;
        return Ok(new
        {
            storageState = snap.State.ToString(),
            storageReason = snap.Reason,
            storageVerified = ver.Verified,
            storageDegradedReason = snap.State == StorageState.Degraded ? snap.Reason : null,
            nasMountActive = snap.MountPoint is not null && snap.IsNetworkMount,
            nasMountHealthy = writable,
            nasIdentityVerified = snap.IdentityVerified,
            mediaRootSentinelOk = snap.SentinelOk,
            mountSource = snap.MountSource,
            mountPoint = snap.MountPoint,
            nasFreeDiskBytes = snap.FreeDiskBytes,
            lastSuccessfulMountAt = snap.LastSuccessfulMountAt,
            lastMountAttemptAt = snap.LastMountAttemptAt,
            lastMountError = snap.LastMountError,
            nextMountRetryAt = snap.NextRetryAt,
            mountAttemptCount = snap.MountAttemptCount,
            smbPortReachable = snap.SmbPortReachable,
            videosMarkedDownloaded = downloaded,
            videosAvailable = writable ? downloaded : 0,
            videosWithMediaMissing = snap.IsWritable && _mediaCache.HasValue ? (long?)_mediaCache.MediaMissing : null,
            videosUnavailableDueToStorage = writable ? 0 : downloaded,
            strayLocalMediaFiles = snap.StrayLocalEntries,
            pausedStorageJobs = paused,
            lastSyntheticStreamOk = ver.LastStreamOk,
            lastSyntheticStreamError = ver.LastError,
            lastSyntheticStreamVerifiedAt = ver.LastStreamAtUtc,
            storageVerifiedAt = ver.VerifiedAtUtc,
            snapshotGeneratedAt = snap.CheckedAt,
            snapshotAgeSeconds = Math.Max(0, (long)(DateTimeOffset.UtcNow - snap.CheckedAt).TotalSeconds),
            isStale = DateTimeOffset.UtcNow - snap.CheckedAt > TimeSpan.FromSeconds(30),
            generation = Interlocked.Increment(ref _generation)
        });
    }

    [HttpPost("api/v1/diagnostics/storage/recover")]
    public ActionResult<object> RecoverStorage()
    {
        var snap = _storageHealth.Snapshot;
        if (snap.IsWritable && _storageHealth.Verification.Verified)
            return Ok(new { requested = false, alreadyHealthy = true, state = snap.State.ToString() });
        if (snap.State is StorageState.Connecting or StorageState.Mounting or StorageState.Recovering)
            return Ok(new { requested = false, alreadyInProgress = true, state = snap.State.ToString() });
        if (DateTimeOffset.UtcNow - _lastRecoverRequest < TimeSpan.FromSeconds(15))
            return Ok(new { requested = false, debounced = true, state = snap.State.ToString() });
        _lastRecoverRequest = DateTimeOffset.UtcNow;
        _storageHealth.RequestRecovery("manual_diagnostics");
        _logger.LogWarning("Manual storage recovery requested from Diagnostics");
        return Ok(new { requested = true, state = snap.State.ToString(), reason = snap.Reason });
    }

    [HttpPost("api/v1/diagnostics/storage/probe")]
    public async Task<ActionResult<object>> ProbeStorage(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(12));
        var started = DateTimeOffset.UtcNow;
        (bool Ok, string Detail) result;
        try { result = await _verifier.ProbeNowAsync(cts.Token); }
        catch (OperationCanceledException) { result = (false, "verification timed out"); }
        var ver = _storageHealth.Verification;
        return Ok(new
        {
            verificationId = Guid.NewGuid(),
            operationStatus = result.Ok ? "completed" : "failed",
            storageVerified = ver.Verified,
            syntheticStreamStatus = ver.LastStreamOk == true ? 206 : (int?)null,
            syntheticStreamBytes = (int?)null,
            syntheticStreamTotalBytes = (long?)null,
            syntheticStreamLatencyMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
            verifiedAt = ver.VerifiedAtUtc,
            failureReason = result.Ok ? null : result.Detail,
            detail = result.Detail
        });
    }

    [HttpGet("api/v1/diagnostics/alerts")]
    public ActionResult<object> Alerts()
    {
        var baseDir = AppContext.BaseDirectory;
        var conf = Path.Combine(baseDir, "config", "alerts.env");
        bool configured = false;
        if (System.IO.File.Exists(conf))
        {
            try
            {
                foreach (var line in System.IO.File.ReadLines(conf))
                {
                    if (line.StartsWith("NTFY_TOPIC=", StringComparison.OrdinalIgnoreCase) && line.Length > "NTFY_TOPIC=".Length) configured = true;
                    if (line.StartsWith("WEBHOOK_URL=", StringComparison.OrdinalIgnoreCase) && line.Length > "WEBHOOK_URL=".Length) configured = true;
                }
            }
            catch { }
        }
        var dir = Path.Combine(baseDir, "data", "alerts");
        var active = new List<object>();
        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.EnumerateFiles(dir, "active.*"))
            {
                var name = Path.GetFileName(f);
                var parts = name.Split('.');
                if (parts.Length < 3) continue;
                active.Add(new
                {
                    incidentId = parts[1],
                    severity = parts[2],
                    since = System.IO.File.GetLastWriteTimeUtc(f)
                });
            }
        }
        DateTimeOffset? lastAttempt = null, lastSuccess = null;
        bool? lastOk = null;
        string? lastFail = null;
        var log = Path.Combine(dir, "alerts.log");
        if (System.IO.File.Exists(log))
        {
            try
            {
                foreach (var line in System.IO.File.ReadLines(log).TakeLast(200).Reverse())
                {
                    if (line.Contains("delivered", StringComparison.OrdinalIgnoreCase))
                    {
                        lastOk ??= true;
                        if (DateTimeOffset.TryParse(line.Split(' ')[0], out var t)) lastSuccess ??= t;
                        lastAttempt ??= lastSuccess;
                    }
                    else if (line.Contains("delivery failed", StringComparison.OrdinalIgnoreCase))
                    {
                        lastOk ??= false;
                        if (DateTimeOffset.TryParse(line.Split(' ')[0], out var t)) lastAttempt ??= t;
                        lastFail ??= line.Length > 200 ? line[..200] : line;
                    }
                }
            }
            catch { }
        }
        return Ok(new
        {
            activeIncidents = active,
            activeIncidentCount = active.Count,
            lastResolvedIncident = (object?)null,
            alertChannelConfigured = configured,
            lastDeliveryAttemptAt = lastAttempt,
            lastDeliverySucceeded = lastOk,
            lastDeliveryFailureReason = lastFail,
            lastSuccessfulDeliveryAt = lastSuccess
        });
    }

    [HttpPost("api/v1/diagnostics/alerts/test")]
    public async Task<ActionResult<object>> TestAlert(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - _lastAlertTest < TimeSpan.FromSeconds(30))
            return StatusCode(429, new ApiError("rate_limited", "Test alert already sent recently.", null, HttpContext.TraceIdentifier));
        _lastAlertTest = DateTimeOffset.UtcNow;
        var script = Environment.GetEnvironmentVariable("UWATCHTUBE_ALERT_SCRIPT")
                     ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "uwatchtube", "uwatchtube", "scripts", "macos", "alert.sh");
        if (!System.IO.File.Exists(script))
            return Ok(new { delivered = false, reason = "alert script not found on server" });
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("/bin/bash",
                $"\"{script}\" INFO diagnostics-test \"Diagnostics test alert\" \"Sent from the Diagnostics screen\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (proc is null) return Ok(new { delivered = false, reason = "could not start alert script" });
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            await proc.WaitForExitAsync(cts.Token);
            var err = await proc.StandardError.ReadToEndAsync(cts.Token);
            return Ok(new { delivered = proc.ExitCode == 0, exitCode = proc.ExitCode, reason = string.IsNullOrWhiteSpace(err) ? null : err.Trim() });
        }
        catch (Exception ex)
        {
            return Ok(new { delivered = false, reason = ex.Message });
        }
    }

    [HttpGet("api/v1/diagnostics/recovery")]
    public async Task<ActionResult<object>> RecoveryEvents([FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        page = Math.Clamp(page, 1, 100);
        pageSize = Math.Clamp(pageSize, 1, 50);
        var types = new[] { "StorageUnavailable", "StoragePaused", "StorageRestored", "StorageResumed",
            "StorageRecoveryVerified", "StorageRecoveryVerificationFailed", "LibraryReconciled",
            "VerifyLibrary", "StorageAudit" };
        var q = _db.SystemEvents.AsNoTracking().Where(e => types.Contains(e.Type));
        var total = await q.LongCountAsync(ct);
        // SystemEvents.Id is monotonic; DateTimeOffset ORDER BY is not portable
        // to the SQLite test provider.
        var rows = await q.OrderByDescending(e => e.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Ok(new
        {
            page, pageSize, total,
            items = rows.Select(e => new
            {
                eventId = e.Id,
                timestamp = e.CreatedAtUtc,
                category = e.Type,
                severity = e.Level == SystemEventLevel.Error ? "error" : e.Level == SystemEventLevel.Warning ? "warning" : "info",
                outcome = e.Type.Contains("Failed", StringComparison.OrdinalIgnoreCase) ? "failed"
                    : e.Type.Contains("Verified", StringComparison.OrdinalIgnoreCase) || e.Type.Contains("Restored", StringComparison.OrdinalIgnoreCase) || e.Type.Contains("Resumed", StringComparison.OrdinalIgnoreCase) ? "succeeded"
                    : "recorded",
                summary = e.Message,
                reason = (string?)null,
                correlationId = (string?)null
            })
        });
    }

    [HttpGet("api/v1/diagnostics/jobs/summary")]
    public async Task<ActionResult<object>> JobsSummary(CancellationToken ct)
    {
        var counts = await _db.Jobs.AsNoTracking().GroupBy(j => j.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        int C(JobStatus s) => counts.FirstOrDefault(x => x.Status == s)?.Count ?? 0;
        int paused = await _db.Jobs.CountAsync(j => j.Status == JobStatus.RetryWaiting
            && j.LastError != null && j.LastError.StartsWith("media_root_unavailable"), ct);
        async Task<object?> Latest(JobType type)
        {
            // Order client-side: SQLite cannot ORDER BY DateTimeOffset.
            var candidates = await _db.Jobs.AsNoTracking().Where(x => x.Type == type)
                .Take(1000).ToListAsync(ct);
            var j = candidates.OrderByDescending(x => x.CreatedAtUtc).FirstOrDefault();
            if (j is null) return null;
            return new
            {
                jobId = j.Id, jobType = j.Type.ToString(), status = j.Status.ToString(),
                progressPercent = j.ProgressPercent, progressText = j.ProgressText,
                createdAt = j.CreatedAtUtc, startedAt = j.StartedAtUtc, completedAt = j.CompletedAtUtc,
                durationMs = j.CompletedAtUtc is null ? (long?)null : (long)(j.CompletedAtUtc.Value - j.CreatedAtUtc).TotalMilliseconds,
                errorMessage = j.LastError
            };
        }
        return Ok(new
        {
            queuedJobs = C(JobStatus.Queued),
            runningJobs = C(JobStatus.Running),
            retryWaitingJobs = C(JobStatus.RetryWaiting),
            pausedStorageJobs = paused,
            failedJobs = C(JobStatus.Failed),
            completedJobs = C(JobStatus.Succeeded),
            latestVerifyLibraryJob = await Latest(JobType.VerifyLibrary),
            latestStorageAuditJob = await Latest(JobType.StorageAudit),
            latestRecoveryVerification = _storageHealth.Verification
        });
    }

    [HttpPost("api/v1/diagnostics/storage/audit")]
    public async Task<ActionResult<object>> StartAudit(CancellationToken ct)
    {
        const string dedupe = "storage-audit";
        var active = await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.DedupeKey == dedupe
            && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting), ct);
        if (active is not null)
            return Ok(new { jobId = active.Id, status = active.Status.ToString(), alreadyRunning = true, submittedAt = active.CreatedAtUtc });
        var id = await _jobs.EnqueueAsync(JobType.StorageAudit, 20, dedupe, null, null, null, 2, ct);
        _logger.LogInformation("Storage audit queued job {Job}", id);
        return Ok(new { jobId = id, status = "Queued", alreadyRunning = false, submittedAt = DateTimeOffset.UtcNow });
    }

    [HttpGet("api/v1/diagnostics/storage/audit/{jobId:guid}")]
    public async Task<ActionResult<object>> AuditStatus(Guid jobId, CancellationToken ct)
    {
        var j = await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (j is null) return NotFound(new ApiError("job_not_found", "Audit job not found.", null, HttpContext.TraceIdentifier));
        object? summary = null;
        var path = Path.Combine(AppContext.BaseDirectory, "data", "state", $"storage-audit-{jobId}.json");
        if (System.IO.File.Exists(path))
        {
            try { summary = System.Text.Json.JsonSerializer.Deserialize<object>(await System.IO.File.ReadAllTextAsync(path, ct)); } catch { }
        }
        return Ok(new
        {
            jobId = j.Id, jobType = j.Type.ToString(), status = j.Status.ToString(),
            progressPercent = j.ProgressPercent, progressText = j.ProgressText,
            startedAt = j.StartedAtUtc, completedAt = j.CompletedAtUtc,
            durationMs = j.CompletedAtUtc is null ? (long?)null : (long)(j.CompletedAtUtc.Value - j.CreatedAtUtc).TotalMilliseconds,
            errorMessage = j.LastError, summary
        });
    }

}
