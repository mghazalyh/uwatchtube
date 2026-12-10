using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

public sealed class EfJobQueue : IJobQueue
{
    private readonly UWatchTubeDbContext _db;
    private readonly ILogger<EfJobQueue> _logger;
    private readonly IServiceScopeFactory _scopes;

    public EfJobQueue(UWatchTubeDbContext db, ILogger<EfJobQueue> logger, IServiceScopeFactory scopes)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
    }

    public async Task<Guid> EnqueueAsync(JobType type, int priority = 0, string? dedupeKey = null, Guid? channelId = null, Guid? videoId = null, string? payloadJson = null, int maxAttempts = 5, CancellationToken ct = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(dedupeKey))
            {
                var existingId = await FindActiveJobIdAsync(dedupeKey, ct);
                if (existingId is not null)
                {
                    _logger.LogInformation("Skipping duplicate active job {DedupeKey} of type {Type}", dedupeKey, type);
                    return existingId.Value;
                }
            }
            return await InsertJobAsync(type, priority, dedupeKey, channelId, videoId, payloadJson, maxAttempts, ct);
        }
        catch (DbUpdateException ex) when (IsDuplicateKeyViolation(ex))
        {
            // Lost a concurrent insert race on the active-dedupe unique index:
            // the winner owns the active job; return it instead of failing.
            var winner = await FindActiveJobIdAsync(dedupeKey!, ct);
            if (winner is not null)
            {
                _logger.LogInformation("Dedupe race resolved for {DedupeKey}: returning active job {JobId}", dedupeKey, winner);
                return winner.Value;
            }
            _logger.LogError(ex, "Failed to enqueue job type {Type} dedupe {DedupeKey}", type, dedupeKey);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enqueue job type {Type} dedupe {DedupeKey}", type, dedupeKey);
            throw;
        }
    }

    private async Task<Guid?> FindActiveJobIdAsync(string dedupeKey, CancellationToken ct)
    {
        var existing = await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(j =>
            j.DedupeKey == dedupeKey &&
            (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting), ct);
        return existing?.Id;
    }

    private async Task<Guid> InsertJobAsync(JobType type, int priority, string? dedupeKey, Guid? channelId, Guid? videoId, string? payloadJson, int maxAttempts, CancellationToken ct)
    {
        var job = new Job
        {
            Type = type,
            Status = JobStatus.Queued,
            Priority = priority,
            DedupeKey = dedupeKey,
            ChannelId = channelId,
            VideoId = videoId,
            PayloadJson = payloadJson,
            MaxAttempts = maxAttempts <= 0 ? 5 : maxAttempts,
            QueuedAtUtc = DateTimeOffset.UtcNow,
            NextAttemptAtUtc = DateTimeOffset.UtcNow,
        };
        _db.Jobs.Add(job);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch
        {
            // A failed insert leaves the entity tracked as Added. Any later
            // SaveChanges on this scope (typically the worker's Complete call)
            // would replay it and fail again on IX_Jobs_DedupeKey, so detach it
            // before the racer's recovery path inspects the queue.
            _db.Entry(job).State = EntityState.Detached;
            throw;
        }
        await AppendLogAsync(job.Id, "Information", $"Enqueued {type}", null, ct);
        _logger.LogInformation("Enqueued job {JobId} type {Type} dedupe {DedupeKey}", job.Id, type, dedupeKey);
        return job.Id;
    }

    /// <summary>
    /// Saves queue changes while surviving a poisoned change tracker. A job
    /// insert that lost the active-dedupe race stays tracked as Added after
    /// its failed SaveChanges, so every later save on the same DbContext (the
    /// worker's Complete call) would replay it and fail on IX_Jobs_DedupeKey.
    /// </summary>
    private async Task SaveJobChangesAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsDuplicateKeyViolation(ex))
        {
            var discarded = 0;
            foreach (var entry in _db.ChangeTracker.Entries<Job>().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
                discarded++;
            }
            if (discarded == 0) throw;
            _logger.LogWarning(ex, "Discarded {Count} stale pending job insert(s) after a duplicate-key conflict; retrying save", discarded);
            await _db.SaveChangesAsync(ct);
        }
    }

    private static bool IsDuplicateKeyViolation(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var msg = e.Message ?? string.Empty;
            if (msg.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("UNIQUE KEY constraint", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("2627", StringComparison.Ordinal)
                || msg.Contains("2601", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public Task<ClaimedJob?> ClaimNextAsync(string workerInstance, CancellationToken ct = default)
        => ClaimNextAsync(workerInstance, null, null, ct);

    private sealed class ClaimRow
    {
        public Guid Id { get; set; }
        public JobType Type { get; set; }
        public Guid? ChannelId { get; set; }
        public Guid? VideoId { get; set; }
        public string? PayloadJson { get; set; }
        public int AttemptCount { get; set; }
        public string? DedupeKey { get; set; }
    }

    private static string TypeList(IReadOnlyCollection<JobType>? types)
        => types is null || types.Count == 0 ? string.Empty : string.Join(",", types.Select(t => (int)t));

    public async Task<ClaimedJob?> ClaimNextAsync(string workerInstance, IReadOnlyCollection<JobType>? onlyTypes, IReadOnlyCollection<JobType>? excludeTypes, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workerInstance))
            throw new ArgumentException("Worker instance required.", nameof(workerInstance));
        try
        {
            var now = DateTimeOffset.UtcNow;
            // Provider-aware atomic claim.
            if (_db.Database.IsSqlServer())
            {
                // Single atomic UPDATE...OUTPUT: candidate selection and the
                // status transition happen in one statement, so concurrent
                // workers can never claim the same row. The outer status
                // re-check makes a lost race affect zero rows instead.
                var only = TypeList(onlyTypes);
                var excl = TypeList(excludeTypes);
                var typeFilter = (only.Length > 0 ? $" AND ([Type] IN ({only}))" : string.Empty)
                    + (excl.Length > 0 ? $" AND ([Type] NOT IN ({excl}))" : string.Empty);
                var sql = $$"""
                    UPDATE TOP (1) [Jobs]
                    SET [Status] = 1, [StartedAtUtc] = SYSUTCDATETIME(), [HeartbeatAtUtc] = SYSUTCDATETIME(),
                        [WorkerInstance] = {0}, [AttemptCount] = [AttemptCount] + 1
                    OUTPUT INSERTED.[Id], INSERTED.[Type], INSERTED.[ChannelId], INSERTED.[VideoId], INSERTED.[PayloadJson], INSERTED.[AttemptCount], INSERTED.[DedupeKey]
                    WHERE [Id] IN (
                        SELECT TOP (1) [Id] FROM [Jobs] WITH (UPDLOCK, READPAST, ROWLOCK)
                        WHERE ([Status] = 0 OR ([Status] = 5 AND [NextAttemptAtUtc] <= SYSUTCDATETIME()))
                          AND ([CancellationRequested] = 0){{typeFilter}}
                        ORDER BY [Priority] DESC, [CreatedAtUtc] ASC
                    )
                    AND ([Status] = 0 OR ([Status] = 5 AND [NextAttemptAtUtc] <= SYSUTCDATETIME()))
                    AND ([CancellationRequested] = 0){{typeFilter}}
                    """;
                // UPDATE...OUTPUT is non-composable: materialize the result set as-is.
                var rows = await _db.Database.SqlQueryRaw<ClaimRow>(sql, workerInstance).ToListAsync(ct);
                var row = rows.FirstOrDefault();
                if (row is null) return null;
                _logger.LogInformation("Worker {Worker} claimed job {JobId} type {Type} attempt {Attempt}", workerInstance, row.Id, row.Type, row.AttemptCount);
                return new ClaimedJob(row.Id, row.Type, row.ChannelId, row.VideoId, row.PayloadJson, row.AttemptCount, row.DedupeKey);
            }
            else
            {
                // Sqlite / fallback: single-writer transaction. Portable: avoid DateTimeOffset
                // comparisons/orderings server-side (Sqlite limitation); filter in memory.
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var candidates = await _db.Jobs.Where(j => (j.Status == JobStatus.Queued || j.Status == JobStatus.RetryWaiting) && !j.CancellationRequested).ToListAsync(ct);
                var filtered = candidates
                    .Where(j => j.Status == JobStatus.Queued || (j.Status == JobStatus.RetryWaiting && (j.NextAttemptAtUtc == null || j.NextAttemptAtUtc <= now)));
                if (onlyTypes is not null && onlyTypes.Count > 0)
                    filtered = filtered.Where(j => onlyTypes.Contains(j.Type));
                if (excludeTypes is not null && excludeTypes.Count > 0)
                    filtered = filtered.Where(j => !excludeTypes.Contains(j.Type));
                var candidate = filtered
                    .OrderByDescending(j => j.Priority).ThenBy(j => j.CreatedAtUtc)
                    .FirstOrDefault();
                if (candidate is null)
                {
                    await tx.RollbackAsync(ct);
                    return null;
                }
                // Re-attach tracked entity.
                var tracked = await _db.Jobs.FirstOrDefaultAsync(j => j.Id == candidate.Id, ct);
                if (tracked is null)
                {
                    await tx.RollbackAsync(ct);
                    return null;
                }
                candidate = tracked;
                candidate.Status = JobStatus.Running;
                candidate.StartedAtUtc = now;
                candidate.HeartbeatAtUtc = now;
                candidate.WorkerInstance = workerInstance;
                candidate.AttemptCount += 1;
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger.LogInformation("Worker {Worker} claimed job {JobId} type {Type}", workerInstance, candidate.Id, candidate.Type);
                return new ClaimedJob(candidate.Id, candidate.Type, candidate.ChannelId, candidate.VideoId, candidate.PayloadJson, candidate.AttemptCount, candidate.DedupeKey);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to claim job for worker {Worker}", workerInstance);
            throw;
        }
    }

    public async Task HeartbeatAsync(Guid jobId, double progressPercent = double.NaN, string? progressText = null, CancellationToken ct = default)
    {
        try
        {
            // Own scope: heartbeats fire from progress callbacks concurrent
            // with the worker's own DbContext use; sharing it races.
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
            if (job is null) return;
            job.HeartbeatAtUtc = DateTimeOffset.UtcNow;
            if (!double.IsNaN(progressPercent))
                job.ProgressPercent = Math.Clamp(progressPercent, 0, 100);
            if (progressText is not null)
                job.ProgressText = progressText.Length > 1024 ? progressText[..1024] : progressText;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Heartbeat failed for job {JobId}", jobId);
        }
    }

    public async Task CompleteAsync(Guid jobId, bool success, string? error = null, bool retry = false, TimeSpan? retryDelay = null, CancellationToken ct = default)
    {
        try
        {
            var job = await _db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
            if (job is null)
            {
                _logger.LogWarning("Complete called for missing job {JobId}", jobId);
                return;
            }
            job.CompletedAtUtc = DateTimeOffset.UtcNow;
            job.LastError = error is not null && error.Length > 2048 ? error[..2048] : error;
            if (success)
            {
                job.Status = JobStatus.Succeeded;
                job.ProgressPercent = 100;
                job.ProgressText = "Completed";
            }
            else if (job.CancellationRequested)
            {
                job.Status = JobStatus.Canceled;
                job.ProgressText = "Canceled";
            }
            else if (retry && JobRetryPolicy.ShouldRetry(job.AttemptCount, job.MaxAttempts))
            {
                job.Status = JobStatus.RetryWaiting;
                var delay = retryDelay ?? JobRetryPolicy.DelayForAttempt(job.AttemptCount);
                job.NextAttemptAtUtc = DateTimeOffset.UtcNow + delay;
                job.CompletedAtUtc = null;
                job.ProgressText = $"Retrying capture at {job.NextAttemptAtUtc:HH:mm:ss} UTC";
            }
            else
            {
                job.Status = JobStatus.Failed;
                job.ProgressText = job.Type == JobType.RecordLiveStream ? "Capture failed" : "Failed";
            }
            await SaveJobChangesAsync(ct);
            await AppendLogAsync(jobId, success ? "Information" : "Error", success ? "Job succeeded" : $"Job {job.Status}: {error}", null, ct);
            _logger.LogInformation("Job {JobId} completed with status {Status}", jobId, job.Status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to complete job {JobId}", jobId);
            throw;
        }
    }

    public async Task DeferAsync(Guid jobId, string reason, TimeSpan delay, CancellationToken ct = default)
    {
        try
        {
            var job = await _db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
            if (job is null) return;
            // Infrastructure outage: refund the attempt consumed at claim time.
            if (job.AttemptCount > 0) job.AttemptCount--;
            job.Status = JobStatus.RetryWaiting;
            job.NextAttemptAtUtc = DateTimeOffset.UtcNow + delay;
            job.CompletedAtUtc = null;
            job.ProgressText = $"Waiting for storage ({reason})";
            job.LastError = reason.Length > 2048 ? reason[..2048] : reason;
            await SaveJobChangesAsync(ct);
            await AppendLogAsync(jobId, "Warning", $"Deferred: {reason}", null, ct);
            _logger.LogInformation("Job {JobId} deferred for storage: {Reason}", jobId, reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to defer job {JobId}", jobId);
            throw;
        }
    }

    public async Task<bool> HasActiveJobAsync(string dedupeKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dedupeKey)) return false;
        try
        {
            return await _db.Jobs.AsNoTracking().AnyAsync(j =>
                j.DedupeKey == dedupeKey &&
                (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting), ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HasActiveJob check failed for {DedupeKey}", dedupeKey);
            throw;
        }
    }

    public async Task RequestCancelAsync(Guid jobId, CancellationToken ct = default)
    {
        var job = await _db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) throw new KeyNotFoundException($"Job {jobId} not found.");
        job.CancellationRequested = true;
        await _db.SaveChangesAsync(ct);
        await AppendLogAsync(jobId, "Warning", "Cancellation requested", null, ct);
        _logger.LogInformation("Cancellation requested for job {JobId}", jobId);
    }

    public async Task<bool> IsCancellationRequestedAsync(Guid jobId, CancellationToken ct = default)
    {
        var job = await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);
        return job?.CancellationRequested == true;
    }

    public async Task AppendLogAsync(Guid jobId, string level, string message, string? dataJson = null, CancellationToken ct = default)
    {
        try
        {
            _db.JobLogs.Add(new JobLog { JobId = jobId, Level = level, Message = message, DataJson = dataJson, TimestampUtc = DateTimeOffset.UtcNow });
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to append log for job {JobId}", jobId);
        }
    }
}
