using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure.Quota;

/// <summary>Cached, non-blocking YouTube Data API quota diagnostic. Google
/// Cloud Monitoring/Service Usage are authoritative; nothing here models quota
/// from app jobs or API-key usage.</summary>
public sealed class YouTubeQuotaService : IYouTubeQuotaService, IDisposable
{
    private const string ConnectInstructions =
        "Connect Google Cloud read-only monitoring: set UWatchTube:GoogleCloudProjectId or GOOGLE_CLOUD_PROJECT, " +
        "enable the Cloud Monitoring API and Service Usage API on that project, and run " +
        "'gcloud auth application-default login --scopes=https://www.googleapis.com/auth/monitoring.read,https://www.googleapis.com/auth/cloud-platform.read-only'. " +
        "Grant roles/monitoring.viewer and roles/serviceusage.serviceUsageViewer to the credential. " +
        "A YouTube Data API key alone cannot read project quota.";

    private readonly UWatchTubeOptions _options;
    private readonly IGoogleQuotaTokenProvider _tokens;
    private readonly IGoogleQuotaApi _api;
    private readonly ILogger<YouTubeQuotaService> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _stateLock = new();

    private YouTubeQuotaSnapshot _snapshot = YouTubeQuotaSnapshot.Initial();
    private DateTimeOffset _snapshotAt = DateTimeOffset.MinValue;
    private int _consecutiveFailures;
    private DateTimeOffset _circuitOpenUntil = DateTimeOffset.MinValue;
    private int _refreshScheduled;

    public YouTubeQuotaService(
        IOptions<UWatchTubeOptions> options,
        IGoogleQuotaTokenProvider tokens,
        IGoogleQuotaApi api,
        ILogger<YouTubeQuotaService> logger,
        TimeProvider? time = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
        if (!HasConfiguredProject())
        {
            var now = _time.GetUtcNow();
            _snapshot = ComposeMissingConfig(null, now, PacificQuotaDay.ForInstant(now),
                MissingProjectMessage, errorCategory: "project-unverified");
        }
    }

    private const string MissingProjectMessage =
        "Google Cloud project ID is not configured. The YouTube API key cannot identify or verify its project. " +
        "Set UWatchTube:GoogleCloudProjectId or GOOGLE_CLOUD_PROJECT to the project that owns the key.";

    private bool HasConfiguredProject() => ResolveConfiguredProjectId() is not null;

    /// <summary>Only an explicit operator setting may name the project whose
    /// quota is read. The value is never derived from YOUTUBE_API_KEY (which
    /// cannot reveal its project), from ADC/gcloud defaults, or from the
    /// credential's quota_project_id. This fails closed instead of silently
    /// reporting another project's limits as uWatchTube's quota.</summary>
    private string? ResolveConfiguredProjectId()
    {
        if (!string.IsNullOrWhiteSpace(_options.GoogleCloudProjectId))
            return _options.GoogleCloudProjectId.Trim();
        foreach (var name in new[]
                 {
                     "GOOGLE_CLOUD_PROJECT", "GCLOUD_PROJECT", "GOOGLE_CLOUD_PROJECT_ID",
                     "UWatchTube__GoogleCloudProjectId",
                 })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }

    public YouTubeQuotaSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            return WithAge(_snapshot, _snapshotAt, _time.GetUtcNow());
        }
    }

    public async Task<YouTubeQuotaSnapshot> GetAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        lock (_stateLock)
        {
            if (!forceRefresh && _snapshotAt != DateTimeOffset.MinValue
                && (now - _snapshotAt).TotalSeconds < Math.Max(0, _options.YouTubeQuotaCacheSeconds))
                return WithAge(_snapshot, _snapshotAt, now);
            if (_circuitOpenUntil > now)
                return CircuitOpenSnapshot(_snapshot, _snapshotAt, _circuitOpenUntil, now);
        }
        return await RefreshAsync(forceRefresh, ct).ConfigureAwait(false);
    }

    public void RequestRefresh()
    {
        var now = _time.GetUtcNow();
        lock (_stateLock)
        {
            if (_circuitOpenUntil > now) return;
            if (_snapshotAt != DateTimeOffset.MinValue
                && (now - _snapshotAt).TotalSeconds < Math.Max(0, _options.YouTubeQuotaCacheSeconds))
                return;
        }
        if (Interlocked.CompareExchange(ref _refreshScheduled, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await RefreshAsync(forceRefresh: true, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("YouTube quota background refresh failed ({Type})", ex.GetType().Name);
            }
            finally { Interlocked.Exchange(ref _refreshScheduled, 0); }
        });
    }

    private async Task<YouTubeQuotaSnapshot> RefreshAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!await _refreshLock.WaitAsync(0, ct).ConfigureAwait(false))
            return GetSnapshot();

        try
        {
            var now = _time.GetUtcNow();
            lock (_stateLock)
            {
                if (!forceRefresh && _snapshotAt != DateTimeOffset.MinValue
                    && (now - _snapshotAt).TotalSeconds < Math.Max(0, _options.YouTubeQuotaCacheSeconds))
                    return WithAge(_snapshot, _snapshotAt, now);
                if (_circuitOpenUntil > now)
                    return CircuitOpenSnapshot(_snapshot, _snapshotAt, _circuitOpenUntil, now);
            }

            var day = PacificQuotaDay.ForInstant(now);
            var projectId = ResolveConfiguredProjectId();
            if (projectId is null)
            {
                // No explicit project means no Google call at all. This avoids
                // presenting another project's limits as uWatchTube quota.
                var snapshot = ComposeMissingConfig(null, now, day,
                    MissingProjectMessage, errorCategory: "project-unverified");
                Store(snapshot, now, success: true);
                return snapshot;
            }

            GoogleQuotaTokenResult token;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                token = await _tokens.GetAsync(timeout.Token).ConfigureAwait(false);
            }

            if (token.AccessToken is null)
            {
                var snapshot = token.MissingConfig
                    ? ComposeMissingConfig(projectId, now, day, token.Error, errorCategory: "unauthenticated")
                    : ComposeUnavailable(projectId, now, day, token.Error ?? "Google credentials were unavailable.",
                        cacheAgeSeconds: 0, errorCategory: "unauthenticated");
                Store(snapshot, now, success: token.MissingConfig);
                return snapshot;
            }

            using var apiTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            apiTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            var end = now > day.StartUtc.AddSeconds(60) ? now : day.StartUtc.AddSeconds(60);

            var usage = await _api.QueryUsageAsync(projectId, token.AccessToken, day.StartUtc, end, apiTimeout.Token)
                .ConfigureAwait(false);
            var limits = await _api.QueryLimitsAsync(projectId, token.AccessToken, apiTimeout.Token).ConfigureAwait(false);
            string? usageError = usage.Failure?.Message ?? usage.Error;

            // A previous-window probe is only evidence that a specific bucket's
            // daily series is published. It is never added to today's usage.
            // Never probe after an authenticated provider failure: a 403 is a
            // statement about the credential/project, not about series absence.
            var needsEvidence = usage.Failure is null
                && (usage.Samples.Count == 0
                    || limits.Limits.Any(l => !HasSeriesForMetric(usage, l.QuotaMetric)));
            if (needsEvidence)
            {
                var probe = await _api.QueryUsageAsync(
                        projectId, token.AccessToken, day.StartUtc.AddDays(-7), day.StartUtc, apiTimeout.Token)
                    .ConfigureAwait(false);
                usage = usage with
                {
                    AnySeriesFound = usage.AnySeriesFound || probe.AnySeriesFound,
                    ObservedSeries = MergeObserved(usage.ObservedSeries, probe.ObservedSeries),
                };
                if (probe.Failure is not null)
                    usage = usage with { Failure = probe.Failure };
                if (usage.Samples.Count == 0 && probe.Error is not null)
                    usageError = probe.Error;
            }

            // A provider 403 is not "no series". Only a successful HTTP 200
            // response with an empty timeSeries array is a no-series result.
            var usageFailure = usage.Failure;
            if (usageFailure is not null && usage.Samples.Count == 0)
            {
                var snapshot = ComposeUnavailable(projectId, now, day,
                    usageError ?? usageFailure.Message, cacheAgeSeconds: 0,
                    errorCategory: usageFailure.CategoryCode,
                    providerHttpStatus: usageFailure.HttpStatus);
                Store(snapshot, now, success: !usageFailure.IsTransient);
                _logger.LogInformation("YouTube quota snapshot refreshed: {State}, provider {Category}",
                    snapshot.State, usageFailure.CategoryCode);
                return snapshot;
            }

            string? errorCategory = usageFailure?.CategoryCode ?? limits.Failure?.CategoryCode;
            int? providerHttpStatus = usageFailure?.HttpStatus ?? limits.Failure?.HttpStatus;
            if (usage.Samples.Count == 0 && !(usage.ObservedSeries?.Count > 0) && usageError is null)
            {
                usageError = "Google Cloud Monitoring returned no YouTube Data API consumer quota usage series for the current Pacific quota day or the previous 7 days. The configured project and the YouTube API key's project cannot be matched from a key, so this project is not verified.";
                errorCategory ??= "no-series";
            }

            var composed = Compose(projectId, now, day, usage, limits, usageError,
                _options.YouTubeQuotaStaleMinutes, cacheAgeSeconds: 0,
                errorCategory: errorCategory, providerHttpStatus: providerHttpStatus);
            Store(composed, now, success: !(usageFailure?.IsTransient ?? false)
                                             && !(limits.Failure?.IsTransient ?? false));
            _logger.LogInformation("YouTube quota snapshot refreshed: {State}, {BucketCount} bucket(s)",
                composed.State, composed.Buckets.Count);
            return composed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var now = _time.GetUtcNow();
            var snapshot = ComposeUnavailable(ResolveConfiguredProjectId(), now, PacificQuotaDay.ForInstant(now),
                "Google quota refresh timed out.", cacheAgeSeconds: 0, errorCategory: "timeout");
            Store(snapshot, now, success: false);
            _logger.LogWarning("YouTube quota refresh timed out");
            return snapshot;
        }
        catch (Exception ex)
        {
            var now = _time.GetUtcNow();
            var snapshot = ComposeUnavailable(ResolveConfiguredProjectId(), now, PacificQuotaDay.ForInstant(now),
                $"Google quota refresh failed ({ex.GetType().Name}).", cacheAgeSeconds: 0, errorCategory: "unknown");
            Store(snapshot, now, success: false);
            _logger.LogWarning("YouTube quota refresh failed: {Type}", ex.GetType().Name);
            return snapshot;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void Store(YouTubeQuotaSnapshot snapshot, DateTimeOffset now, bool success)
    {
        lock (_stateLock)
        {
            _snapshot = snapshot;
            _snapshotAt = now;
            if (success)
            {
                _consecutiveFailures = 0;
                _circuitOpenUntil = DateTimeOffset.MinValue;
            }
            else if (snapshot.State == YouTubeQuotaState.Unavailable && snapshot.Buckets.Count == 0)
            {
                _consecutiveFailures++;
                if (_consecutiveFailures >= 3)
                    _circuitOpenUntil = now.AddMinutes(5);
            }
        }
    }

    private static YouTubeQuotaSnapshot CircuitOpenSnapshot(
        YouTubeQuotaSnapshot snapshot, DateTimeOffset snapshotAt, DateTimeOffset openUntil, DateTimeOffset now)
    {
        var state = snapshot.Buckets.Any(b => b.UsedUnits is not null && b.LimitUnits is not null)
            ? YouTubeQuotaState.Stale
            : YouTubeQuotaState.Unavailable;
        var error = $"Google quota checks are paused after repeated failures; retrying after {openUntil:HH:mm:ss} UTC.";
        return snapshot with
        {
            State = state,
            CacheAgeSeconds = snapshotAt == DateTimeOffset.MinValue ? null : AgeSeconds(snapshotAt, now),
            Error = error,
            Reason = state == YouTubeQuotaState.Unavailable ? error : snapshot.Reason,
        };
    }

    private static YouTubeQuotaSnapshot WithAge(
        YouTubeQuotaSnapshot snapshot, DateTimeOffset snapshotAt, DateTimeOffset now)
        => snapshot with { CacheAgeSeconds = snapshotAt == DateTimeOffset.MinValue ? null : AgeSeconds(snapshotAt, now) };

    private static long AgeSeconds(DateTimeOffset snapshotAt, DateTimeOffset now)
        => Math.Max(0, (long)(now - snapshotAt).TotalSeconds);

    public static YouTubeQuotaSnapshot ComposeMissingConfig(
        string? projectId, DateTimeOffset now, QuotaDayWindow day, string? error,
        string? errorCategory = null, int? providerHttpStatus = null)
        => new(
            YouTubeQuotaState.MissingConfig,
            YouTubeQuotaSnapshot.GoogleMonitoringSource,
            projectId,
            now,
            day.StartUtc,
            day.EndUtc,
            day.EndUtc,
            day.LocalDate.ToString("yyyy-MM-dd"),
            PacificQuotaDay.FormatPt(day.EndUtc),
            PacificQuotaDay.FormatSgt(day.EndUtc),
            0,
            false,
            string.IsNullOrWhiteSpace(error) ? "Google Cloud quota monitoring is not configured." : error,
            "Connect Google Cloud read-only monitoring to see Google's real quota usage.",
            ConnectInstructions,
            Array.Empty<YouTubeQuotaBucket>(),
            null,
            errorCategory,
            providerHttpStatus);

    public static YouTubeQuotaSnapshot ComposeUnavailable(
        string? projectId, DateTimeOffset now, QuotaDayWindow day, string error, long? cacheAgeSeconds = null,
        string? errorCategory = null, int? providerHttpStatus = null)
        => new(
            YouTubeQuotaState.Unavailable,
            YouTubeQuotaSnapshot.GoogleMonitoringSource,
            projectId,
            now,
            day.StartUtc,
            day.EndUtc,
            day.EndUtc,
            day.LocalDate.ToString("yyyy-MM-dd"),
            PacificQuotaDay.FormatPt(day.EndUtc),
            PacificQuotaDay.FormatSgt(day.EndUtc),
            cacheAgeSeconds,
            true,
            error,
            error,
            ConnectInstructions,
            Array.Empty<YouTubeQuotaBucket>(),
            null,
            errorCategory,
            providerHttpStatus);

    private sealed record BucketCandidate(
        string QuotaMetric, string? DisplayName, string? LimitName, GoogleQuotaLimit? Limit);

    public static YouTubeQuotaSnapshot Compose(
        string? projectId,
        DateTimeOffset now,
        QuotaDayWindow day,
        GoogleQuotaUsageResult usage,
        GoogleQuotaLimitsResult limits,
        string? usageError,
        int staleMinutes,
        long? cacheAgeSeconds = null,
        string? errorCategory = null,
        int? providerHttpStatus = null)
    {
        var candidates = new List<BucketCandidate>();
        var seenMetrics = new HashSet<string>(StringComparer.Ordinal);

        foreach (var limit in limits.Limits)
        {
            if (string.IsNullOrWhiteSpace(limit.QuotaMetric)) continue;
            if (!seenMetrics.Add(limit.QuotaMetric)) continue;
            candidates.Add(new BucketCandidate(
                limit.QuotaMetric, limit.DisplayName, limit.LimitName, limit));
        }

        // Usage-only buckets are included only when they look like a daily
        // YouTube bucket and are not already defined by a configured limit.
        foreach (var group in usage.Samples
                     .Where(s => !seenMetrics.Contains(s.QuotaMetric))
                     .GroupBy(s => s.QuotaMetric, StringComparer.Ordinal))
        {
            var sample = group.OrderByDescending(s => s.AsOfUtc).First();
            if (GoogleQuotaApi.IsClearlyNonDailyLimitName(sample.LimitName)) continue;
            var names = group.Select(s => NormalizeLimitName(s.LimitName))
                .Distinct(StringComparer.Ordinal).ToList();
            if (names.Count > 1) continue;
            candidates.Add(new BucketCandidate(sample.QuotaMetric, null, sample.LimitName, null));
        }

        var primaryCandidates = candidates.Where(IsPrimaryLike).ToList();
        var searchCandidates = candidates.Where(IsSearchLike).ToList();
        var videoCandidates = candidates.Where(IsVideoInsertLike).ToList();

        // A role is only assigned when Google's metadata identifies exactly
        // one candidate. Ambiguity never becomes a guessed primary bucket.
        var primary = primaryCandidates.Count == 1 ? primaryCandidates[0] : null;
        var search = searchCandidates.Count == 1 ? searchCandidates[0] : null;
        var video = videoCandidates.Count == 1 ? videoCandidates[0] : null;

        var observed = usage.ObservedSeries ?? Array.Empty<GoogleQuotaObservedSeries>();
        var buckets = new List<YouTubeQuotaBucket>();
        foreach (var candidate in candidates)
        {
            var isPrimary = ReferenceEquals(candidate, primary);
            var selected = SelectDailyUsage(usage.Samples, candidate);
            long? used;
            DateTimeOffset? asOf;
            if (selected.Count > 0)
            {
                used = selected.Aggregate(0L, (acc, s) => SafeAdd(acc, s.Units));
                asOf = selected.Max(s => s.AsOfUtc);
            }
            else if (HasDailyEvidence(observed, candidate))
            {
                used = 0;
                asOf = now;
            }
            else
            {
                used = null;
                asOf = null;
            }

            var limitUnits = candidate.Limit?.Limit;
            var percent = used is >= 0 && limitUnits is > 0
                ? Math.Round(used.Value * 100.0 / limitUnits.Value, 2)
                : (double?)null;
            var remaining = used is not null && limitUnits is not null
                ? Math.Max(0, limitUnits.Value - used.Value)
                : (long?)null;
            var isStale = selected.Count > 0 && asOf is not null
                && now - asOf > TimeSpan.FromMinutes(Math.Max(1, staleMinutes));
            var status = used is null || limitUnits is null
                ? "unavailable"
                : isStale ? "stale" : "ok";

            string? note = null;
            if (used is null)
            {
                note = "Google did not publish a daily usage series for this bucket in the current or previous 7-day window; it is not treated as zero.";
            }
            else if (limitUnits is null)
            {
                note = "Configured daily limit was not available from Service Usage or Monitoring; no percentage is shown.";
            }
            else if (selected.Count == 0)
            {
                note = "No usage points in the current Pacific quota day; zero is inferred because Google published this bucket's daily series in the current or previous 7-day window.";
            }

            buckets.Add(new YouTubeQuotaBucket(
                candidate.QuotaMetric,
                candidate.DisplayName ?? candidate.QuotaMetric,
                candidate.LimitName,
                candidate.Limit?.Unit ?? "quota units/day",
                used,
                limitUnits,
                remaining,
                percent,
                isPrimary,
                asOf,
                status,
                note));
        }

        buckets = buckets
            .OrderByDescending(b => b.IsPrimary)
            .ThenBy(b => BucketRank(b.QuotaMetric, search, video))
            .ThenBy(b => b.QuotaMetric, StringComparer.Ordinal)
            .ToList();

        var primaryBucket = buckets.FirstOrDefault(b => b.IsPrimary);
        var primaryComplete = primaryBucket is not null
            && primaryBucket.UsedUnits is not null
            && primaryBucket.LimitUnits is not null;
        var isOverallStale = primaryComplete
            && primaryBucket!.AsOfUtc is { } primaryAsOf
            && now - primaryAsOf > TimeSpan.FromMinutes(Math.Max(1, staleMinutes));

        // OK requires the identified primary shared bucket. A complete search
        // or video bucket alone is never enough.
        var state = !primaryComplete
            ? YouTubeQuotaState.Unavailable
            : isOverallStale ? YouTubeQuotaState.Stale : YouTubeQuotaState.Ok;

        var errors = new[] { usageError, limits.Error }
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e!)
            .Distinct()
            .ToList();
        string? error = errors.Count > 0 ? string.Join("; ", errors) : null;

        string? unavailableReason = null;
        if (primary is null)
        {
            unavailableReason = primaryCandidates.Count == 0
                ? "Google metadata did not identify a default daily 'Queries' quota bucket; no percentage is shown rather than treating another bucket as the default."
                : "Google metadata matched more than one possible default daily quota bucket; the primary bucket is ambiguous, so no percentage is shown.";
        }
        else if (primaryBucket is null || primaryBucket.UsedUnits is null)
        {
            unavailableReason = "Google did not publish usage for the primary daily quota bucket; it is not inferred to be zero.";
        }
        else if (primaryBucket.LimitUnits is null)
        {
            unavailableReason = "Google did not return a configured daily limit for the primary quota bucket.";
        }
        else if (!primaryComplete)
        {
            unavailableReason = "Google did not return a complete usage + configured-limit pair for the primary daily quota bucket.";
        }

        if (state == YouTubeQuotaState.Unavailable)
        {
            error = string.Join("; ", new[] { error, unavailableReason }
                .Where(e => !string.IsNullOrWhiteSpace(e)));
        }

        var reason = state == YouTubeQuotaState.Unavailable ? error : null;
        var projection = primaryComplete ? BuildProjection(primaryBucket, now, day) : null;
        return new YouTubeQuotaSnapshot(
            state,
            YouTubeQuotaSnapshot.GoogleMonitoringSource,
            projectId,
            primaryBucket?.AsOfUtc ?? usage.LatestAsOfUtc ?? now,
            day.StartUtc,
            day.EndUtc,
            day.EndUtc,
            day.LocalDate.ToString("yyyy-MM-dd"),
            PacificQuotaDay.FormatPt(day.EndUtc),
            PacificQuotaDay.FormatSgt(day.EndUtc),
            cacheAgeSeconds,
            !primaryComplete || buckets.Any(b => b.UsedUnits is null || b.LimitUnits is null),
            error,
            reason,
            state is YouTubeQuotaState.Ok or YouTubeQuotaState.Stale ? null : ConnectInstructions,
            buckets,
            projection,
            state is YouTubeQuotaState.Ok or YouTubeQuotaState.Stale ? null : errorCategory,
            state is YouTubeQuotaState.Ok or YouTubeQuotaState.Stale ? null : providerHttpStatus);
    }

    private static IReadOnlyList<GoogleQuotaUsageSample> SelectDailyUsage(
        IReadOnlyList<GoogleQuotaUsageSample> samples, BucketCandidate candidate)
    {
        var forMetric = samples
            .Where(s => s.QuotaMetric.Equals(candidate.QuotaMetric, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (forMetric.Count == 0) return Array.Empty<GoogleQuotaUsageSample>();

        var wanted = NormalizeLimitName(candidate.LimitName);
        if (wanted.Length > 0)
        {
            var exact = forMetric
                .Where(s => NormalizeLimitName(s.LimitName) == wanted)
                .ToList();
            if (exact.Count > 0) return exact;
        }

        // Service Usage and Monitoring use different limit-name vocabularies
        // (for example "/project" vs "Queries per day"), so accept the only
        // daily-ish name for this quota_metric. Any ambiguity fails closed.
        var dailyish = forMetric
            .Where(s => !GoogleQuotaApi.IsClearlyNonDailyLimitName(s.LimitName))
            .ToList();
        if (dailyish.Count == 0) return Array.Empty<GoogleQuotaUsageSample>();

        // A specifically-named bucket cannot be matched to an unnamed series:
        // that series might be a per-minute or per-user bucket.
        if (wanted.Length > 0
            && dailyish.All(s => NormalizeLimitName(s.LimitName).Length == 0))
            return Array.Empty<GoogleQuotaUsageSample>();

        var names = dailyish.Select(s => NormalizeLimitName(s.LimitName))
            .Distinct(StringComparer.Ordinal).ToList();
        if (names.Count > 1) return Array.Empty<GoogleQuotaUsageSample>();
        return dailyish;
    }

    private static bool HasDailyEvidence(
        IReadOnlyList<GoogleQuotaObservedSeries> observed, BucketCandidate candidate)
    {
        var forMetric = observed
            .Where(o => o.QuotaMetric.Equals(candidate.QuotaMetric, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (forMetric.Count == 0) return false;

        var wanted = NormalizeLimitName(candidate.LimitName);
        if (wanted.Length > 0
            && forMetric.Any(o => NormalizeLimitName(o.LimitName) == wanted))
            return true;

        var dailyish = forMetric
            .Where(o => !GoogleQuotaApi.IsClearlyNonDailyLimitName(o.LimitName))
            .ToList();
        if (wanted.Length > 0
            && dailyish.All(o => NormalizeLimitName(o.LimitName).Length == 0))
            return false;

        var names = dailyish.Select(o => NormalizeLimitName(o.LimitName))
            .Distinct(StringComparer.Ordinal).ToList();
        return names.Count == 1;
    }

    private static string NormalizeLimitName(string? limitName)
        => string.IsNullOrWhiteSpace(limitName)
            ? string.Empty
            : limitName.Replace(" ", string.Empty).Trim().ToLowerInvariant();

    private static bool IsPrimaryLike(BucketCandidate candidate)
    {
        if (IsSearchLike(candidate) || IsVideoInsertLike(candidate)) return false;
        var hint = Hint(candidate);
        if (hint.Contains("queries", StringComparison.Ordinal)) return true;
        var metric = candidate.QuotaMetric.ToLowerInvariant();
        return metric.EndsWith("/default", StringComparison.Ordinal)
               || metric.EndsWith("/queries", StringComparison.Ordinal);
    }

    private static bool IsSearchLike(BucketCandidate candidate)
        => Hint(candidate).Contains("search", StringComparison.Ordinal);

    private static bool IsVideoInsertLike(BucketCandidate candidate)
    {
        var hint = Hint(candidate);
        return hint.Contains("video", StringComparison.Ordinal)
               || hint.Contains("upload", StringComparison.Ordinal)
               || hint.Contains("insert", StringComparison.Ordinal);
    }

    private static string Hint(BucketCandidate candidate)
        => $"{candidate.QuotaMetric} {candidate.DisplayName} {candidate.LimitName}".ToLowerInvariant();

    private static int BucketRank(string quotaMetric, BucketCandidate? search, BucketCandidate? video)
    {
        if (search is not null
            && quotaMetric.Equals(search.QuotaMetric, StringComparison.OrdinalIgnoreCase)) return 0;
        if (video is not null
            && quotaMetric.Equals(video.QuotaMetric, StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private static bool HasSeriesForMetric(GoogleQuotaUsageResult usage, string quotaMetric)
        => usage.Samples.Any(s => s.QuotaMetric.Equals(quotaMetric, StringComparison.OrdinalIgnoreCase))
           || (usage.ObservedSeries?.Any(o =>
               o.QuotaMetric.Equals(quotaMetric, StringComparison.OrdinalIgnoreCase)) ?? false);

    private static IReadOnlyList<GoogleQuotaObservedSeries> MergeObserved(
        IReadOnlyList<GoogleQuotaObservedSeries>? first,
        IReadOnlyList<GoogleQuotaObservedSeries>? second)
    {
        var merged = new Dictionary<string, GoogleQuotaObservedSeries>(StringComparer.Ordinal);
        foreach (var series in (first ?? Array.Empty<GoogleQuotaObservedSeries>())
                     .Concat(second ?? Array.Empty<GoogleQuotaObservedSeries>()))
        {
            var key = series.QuotaMetric + "\u001f" + (series.LimitName ?? string.Empty);
            merged[key] = series;
        }
        return merged.Values.ToList();
    }

    private static long SafeAdd(long a, long b)
        => a > long.MaxValue - b ? long.MaxValue : a + b;

    private static YouTubeQuotaProjection? BuildProjection(
        YouTubeQuotaBucket? primary, DateTimeOffset now, QuotaDayWindow day)
    {
        if (primary?.UsedUnits is not { } used) return null;
        var month = PacificQuotaDay.ForMonth(now);
        var elapsed = Math.Clamp((now - day.StartUtc).TotalSeconds / Math.Max(1, day.Length.TotalSeconds), 0, 1);
        if (elapsed <= 0) return null;
        var fraction = Math.Max(elapsed, 0.05);
        var projectedDaily = (long)Math.Round(used / fraction, MidpointRounding.AwayFromZero);
        var daysInMonth = (month.EndUtc - month.StartUtc).TotalDays;
        var projectedMonth = (long)Math.Round(projectedDaily * daysInMonth, MidpointRounding.AwayFromZero);
        return new YouTubeQuotaProjection(
            "Extrapolated from current-day usage; estimate only, not a Google measurement.",
            projectedDaily,
            projectedMonth,
            month.StartUtc,
            month.EndUtc);
    }

    public void Dispose() => _refreshLock.Dispose();
}
