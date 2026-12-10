using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure.Quota;

/// <summary>Carries only a sanitized, classified provider failure. The raw
/// Google error body is never attached to the exception or logged.</summary>
public sealed class GoogleQuotaApiException : Exception
{
    public GoogleQuotaApiException(GoogleQuotaFailure failure)
        : base(failure.Message) => Failure = failure;

    public GoogleQuotaFailure Failure { get; }
}

/// <summary>Read-only client for Google Cloud Monitoring quota metrics and
/// Service Usage quota limits. Only GET requests are issued.
///
/// YouTube's daily quota buckets are rate/windowed quota, so usage comes from
/// <see cref="RateUsageMetric"/> DELTA points only. Bucket identity is taken
/// from Google's own metric labels and Service Usage metadata; no quota_metric
/// ID is assumed to be the default pool.</summary>
public sealed class GoogleQuotaApi : IGoogleQuotaApi
{
    public const string YouTubeService = "youtube.googleapis.com";

    public const string RateUsageMetric = "serviceruntime.googleapis.com/quota/rate/net_usage";
    public const string LimitMetric = "serviceruntime.googleapis.com/quota/limit";

    private const int MaxTimeSeriesPages = 10;

    private readonly IHttpClientFactory _httpFactory;
    private readonly UWatchTubeOptions _options;
    private readonly ILogger<GoogleQuotaApi> _logger;

    public GoogleQuotaApi(
        IHttpClientFactory httpFactory,
        IOptions<UWatchTubeOptions> options,
        ILogger<GoogleQuotaApi> logger)
    {
        _httpFactory = httpFactory ?? throw new ArgumentNullException(nameof(httpFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<GoogleQuotaUsageResult> QueryUsageAsync(
        string projectId, string accessToken, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct = default)
    {
        var errors = new List<string>();
        var samples = new Dictionary<string, GoogleQuotaUsageSample>(StringComparer.Ordinal);
        var observed = new Dictionary<string, GoogleQuotaObservedSeries>(StringComparer.Ordinal);
        var anySeries = false;
        DateTimeOffset? latest = null;
        GoogleQuotaFailure? failure = null;

        try
        {
            var pages = await GetTimeSeriesPagesAsync(
                    projectId, accessToken, RateUsageMetric, startUtc, endUtc, ct)
                .ConfigureAwait(false);
            foreach (var json in pages)
            {
                var parsed = ParseUsageJson(json, fallbackAsOf: null,
                    windowStartUtc: startUtc, windowEndUtc: endUtc);
                anySeries |= parsed.AnySeriesFound;
                if (parsed.LatestAsOfUtc is { } asOf && (latest is null || asOf > latest)) latest = asOf;
                foreach (var sample in parsed.Samples) MergeUsage(samples, sample);
                foreach (var series in parsed.ObservedSeries ?? Array.Empty<GoogleQuotaObservedSeries>())
                    observed[ObservedKey(series.QuotaMetric, series.LimitName)] = series;
                if (parsed.Error is not null) errors.Add(parsed.Error);
            }
        }
        catch (GoogleQuotaApiException ex)
        {
            failure = ex.Failure;
            errors.Add(ex.Failure.Message);
        }
        catch (OperationCanceledException)
        {
            failure = BuildFailure(GoogleQuotaErrorCategory.Timeout, null);
            errors.Add(failure.Message);
        }
        catch (HttpRequestException)
        {
            failure = BuildFailure(GoogleQuotaErrorCategory.Network, null);
            errors.Add(failure.Message);
        }
        catch (JsonException)
        {
            failure = BuildFailure(GoogleQuotaErrorCategory.InvalidResponse, null);
            errors.Add(failure.Message);
        }

        var error = samples.Count == 0 && errors.Count > 0 ? string.Join("; ", errors.Distinct()) : null;
        return new GoogleQuotaUsageResult(
            samples.Values.ToList(), anySeries, latest, error, observed.Values.ToList(), failure);
    }

    public async Task<GoogleQuotaLimitsResult> QueryLimitsAsync(
        string projectId, string accessToken, CancellationToken ct = default)
    {
        var limits = new Dictionary<string, GoogleQuotaLimit>(StringComparer.Ordinal);
        var errors = new List<string>();
        var failures = new List<GoogleQuotaFailure>();

        try
        {
            foreach (var limit in await QueryServiceUsageLimitsAsync(projectId, accessToken, ct).ConfigureAwait(false))
                if (!limits.ContainsKey(limit.QuotaMetric)) limits[limit.QuotaMetric] = limit;
        }
        catch (GoogleQuotaApiException ex)
        {
            failures.Add(ex.Failure);
            errors.Add($"Service Usage quota read failed: {ex.Failure.Message}");
        }
        catch (OperationCanceledException)
        {
            var failure = BuildFailure(GoogleQuotaErrorCategory.Timeout, null);
            failures.Add(failure);
            errors.Add($"Service Usage quota read failed: {failure.Message}");
        }
        catch (HttpRequestException)
        {
            var failure = BuildFailure(GoogleQuotaErrorCategory.Network, null);
            failures.Add(failure);
            errors.Add($"Service Usage quota read failed: {failure.Message}");
        }
        catch (JsonException)
        {
            var failure = BuildFailure(GoogleQuotaErrorCategory.InvalidResponse, null);
            failures.Add(failure);
            errors.Add($"Service Usage quota read failed: {failure.Message}");
        }

        try
        {
            var end = DateTimeOffset.UtcNow;
            var pages = await GetTimeSeriesPagesAsync(
                    projectId, accessToken, LimitMetric, end.AddHours(-48), end, ct)
                .ConfigureAwait(false);
            foreach (var json in pages)
            {
                foreach (var limit in ParseMonitoringLimits(json))
                    if (!limits.ContainsKey(limit.QuotaMetric)) limits[limit.QuotaMetric] = limit;
            }
        }
        catch (GoogleQuotaApiException ex)
        {
            failures.Add(ex.Failure);
            errors.Add($"Google Monitoring quota/limit read failed: {ex.Failure.Message}");
        }
        catch (OperationCanceledException)
        {
            var failure = BuildFailure(GoogleQuotaErrorCategory.Timeout, null);
            failures.Add(failure);
            errors.Add($"Google Monitoring quota/limit read failed: {failure.Message}");
        }
        catch (HttpRequestException)
        {
            var failure = BuildFailure(GoogleQuotaErrorCategory.Network, null);
            failures.Add(failure);
            errors.Add($"Google Monitoring quota/limit read failed: {failure.Message}");
        }
        catch (JsonException)
        {
            var failure = BuildFailure(GoogleQuotaErrorCategory.InvalidResponse, null);
            failures.Add(failure);
            errors.Add($"Google Monitoring quota/limit read failed: {failure.Message}");
        }

        var error = limits.Count == 0 && errors.Count > 0 ? string.Join("; ", errors.Distinct()) : null;
        return new GoogleQuotaLimitsResult(limits.Values.ToList(), error, MostSignificant(failures));
    }

    private async Task<IReadOnlyList<string>> GetTimeSeriesPagesAsync(
        string projectId, string accessToken, string metricType,
        DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct)
    {
        var pages = new List<string>();
        string? pageToken = null;
        for (var page = 0; page < MaxTimeSeriesPages; page++)
        {
            var filter = $"metric.type=\"{metricType}\" AND resource.type=\"consumer_quota\" AND resource.labels.service=\"{YouTubeService}\"";
            var url = $"https://monitoring.googleapis.com/v3/projects/{Uri.EscapeDataString(projectId)}/timeSeries"
                      + $"?filter={Uri.EscapeDataString(filter)}"
                      + $"&interval.startTime={Uri.EscapeDataString(FormatUtc(startUtc))}"
                      + $"&interval.endTime={Uri.EscapeDataString(FormatUtc(endUtc))}"
                      + "&view=FULL";
            if (!string.IsNullOrWhiteSpace(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            var json = await GetJsonAsync(url, accessToken, ct).ConfigureAwait(false);
            pages.Add(json);
            pageToken = ParseNextPageToken(json);
            if (string.IsNullOrWhiteSpace(pageToken)) break;
        }
        return pages;
    }

    private async Task<IReadOnlyList<GoogleQuotaLimit>> QueryServiceUsageLimitsAsync(
        string projectId, string accessToken, CancellationToken ct)
    {
        var all = new List<GoogleQuotaLimit>();
        string? pageToken = null;
        for (var page = 0; page < 5; page++)
        {
            var url = $"https://serviceusage.googleapis.com/v1beta1/projects/{Uri.EscapeDataString(projectId)}"
                      + $"/services/{YouTubeService}/consumerQuotaMetrics?pageSize=200&view=FULL";
            if (!string.IsNullOrWhiteSpace(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            var json = await GetJsonAsync(url, accessToken, ct).ConfigureAwait(false);
            var parsed = ParseServiceUsageLimitsPage(json);
            all.AddRange(parsed.Limits);
            pageToken = parsed.NextPageToken;
            if (string.IsNullOrWhiteSpace(pageToken)) break;
        }
        return all;
    }

    private async Task<string> GetJsonAsync(string url, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _httpFactory.CreateClient("google-quota")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        // Read the body only to classify the provider failure. Google's body is
        // discarded here and never stored, logged, or returned to clients.
        var providerStatus = (int)response.StatusCode;
        var existing = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var category = ClassifyFailure(providerStatus, existing);
        var failure = BuildFailure(category, providerStatus);
        _logger.LogWarning("Google quota read returned {Status} ({Category}); no response body logged",
            providerStatus, category);
        throw new GoogleQuotaApiException(failure);
    }

    /// <summary>Maps only the provider status and a small set of error
    /// identifiers/messages to a closed category set. Raw bodies are not kept.</summary>
    internal static GoogleQuotaErrorCategory ClassifyFailure(int status, string? responseBody)
    {
        if (status == (int)HttpStatusCode.Unauthorized)
            return GoogleQuotaErrorCategory.Unauthenticated;
        if (status == (int)HttpStatusCode.NotFound)
            return GoogleQuotaErrorCategory.NotFound;
        if (status == (int)HttpStatusCode.TooManyRequests)
            return GoogleQuotaErrorCategory.RateLimited;

        var text = ExtractErrorIdentifiers(responseBody);
        if (status == (int)HttpStatusCode.Forbidden)
        {
            if (text.Contains("billing", StringComparison.OrdinalIgnoreCase)
                || text.Contains("BILLING_DISABLED", StringComparison.OrdinalIgnoreCase)
                || text.Contains("requires billing", StringComparison.OrdinalIgnoreCase))
                return GoogleQuotaErrorCategory.BillingRequired;
            return GoogleQuotaErrorCategory.PermissionDenied;
        }

        if (status is >= 500 and <= 599)
            return GoogleQuotaErrorCategory.Unknown;
        return GoogleQuotaErrorCategory.Unknown;
    }

    private static string ExtractErrorIdentifiers(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object)
                return string.Empty;

            var parts = new List<string>();
            foreach (var name in new[] { "status", "message", "reason" })
            {
                var value = GetString(error, name);
                if (!string.IsNullOrWhiteSpace(value)) parts.Add(value);
            }
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.ValueKind != JsonValueKind.Object) continue;
                    var reason = GetString(detail, "reason");
                    if (!string.IsNullOrWhiteSpace(reason)) parts.Add(reason);
                }
            }
            var joined = string.Join(" ", parts);
            return joined.Length <= 2048 ? joined : joined[..2048];
        }
        catch (JsonException)
        {
            // Non-JSON bodies are still not retained; classify by status only.
            return string.Empty;
        }
    }

    public static GoogleQuotaFailure BuildFailure(GoogleQuotaErrorCategory category, int? httpStatus)
        => new(category, httpStatus, DescribeFailure(category, httpStatus));

    public static string DescribeFailure(GoogleQuotaErrorCategory category, int? httpStatus)
    {
        var suffix = httpStatus is { } s ? $" (HTTP {s})" : string.Empty;
        return category switch
        {
            GoogleQuotaErrorCategory.BillingRequired =>
                "Cloud Monitoring requires billing to be enabled on the configured Google Cloud project" + suffix + ".",
            GoogleQuotaErrorCategory.PermissionDenied =>
                "Google Cloud Monitoring denied access to the configured project" + suffix + " permission denied.",
            GoogleQuotaErrorCategory.Unauthenticated =>
                "Google Cloud Monitoring rejected the read-only credentials" + suffix + ".",
            GoogleQuotaErrorCategory.NotFound =>
                "The configured Google Cloud project or Monitoring resource was not found" + suffix + ".",
            GoogleQuotaErrorCategory.RateLimited =>
                "Google Cloud Monitoring rate-limited the quota check" + suffix + ".",
            GoogleQuotaErrorCategory.Timeout =>
                "Google Cloud Monitoring request timed out.",
            GoogleQuotaErrorCategory.Network =>
                "Google Cloud Monitoring was unreachable.",
            GoogleQuotaErrorCategory.InvalidResponse =>
                "Google Cloud Monitoring returned an unreadable response.",
            _ => "Google Cloud Monitoring query failed" + suffix + ".",
        };
    }

    private static GoogleQuotaFailure? MostSignificant(IReadOnlyList<GoogleQuotaFailure> failures)
    {
        if (failures.Count == 0) return null;
        return failures.OrderBy(f => FailurePriority(f.Category)).First();
    }

    private static int FailurePriority(GoogleQuotaErrorCategory category) => category switch
    {
        GoogleQuotaErrorCategory.BillingRequired => 0,
        GoogleQuotaErrorCategory.PermissionDenied => 1,
        GoogleQuotaErrorCategory.Unauthenticated => 2,
        GoogleQuotaErrorCategory.NotFound => 3,
        GoogleQuotaErrorCategory.RateLimited => 4,
        GoogleQuotaErrorCategory.Timeout => 5,
        GoogleQuotaErrorCategory.Network => 6,
        GoogleQuotaErrorCategory.InvalidResponse => 7,
        _ => 8,
    };

    private static string FormatUtc(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    // ---- Pure parsers (public for unit tests) ----

    public static GoogleQuotaUsageResult ParseUsageJson(
        string json,
        DateTimeOffset? fallbackAsOf = null,
        DateTimeOffset? windowStartUtc = null,
        DateTimeOffset? windowEndUtc = null)
    {
        var samples = new Dictionary<string, GoogleQuotaUsageSample>(StringComparer.Ordinal);
        var observed = new Dictionary<string, GoogleQuotaObservedSeries>(StringComparer.Ordinal);
        var anyValidSeries = false;
        DateTimeOffset? latest = null;
        if (string.IsNullOrWhiteSpace(json))
            return new(Array.Empty<GoogleQuotaUsageSample>(), false, null, null, Array.Empty<GoogleQuotaObservedSeries>());

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("timeSeries", out var seriesArray)
            || seriesArray.ValueKind != JsonValueKind.Array)
            return new(Array.Empty<GoogleQuotaUsageSample>(), false, null, null, Array.Empty<GoogleQuotaObservedSeries>());

        foreach (var series in seriesArray.EnumerateArray())
        {
            var metricType = GetNestedString(series, "metric", "type");
            if (!string.Equals(metricType, RateUsageMetric, StringComparison.Ordinal)) continue;
            var quotaMetric = GetNestedString(series, "metric", "labels", "quota_metric");
            var service = GetNestedString(series, "resource", "labels", "service");
            var limitName = GetNestedString(series, "metric", "labels", "limit_name");
            if (string.IsNullOrWhiteSpace(quotaMetric)) continue;
            if (!string.IsNullOrWhiteSpace(service) && !service.Equals(YouTubeService, StringComparison.OrdinalIgnoreCase))
                continue;

            anyValidSeries = true;
            // Only daily-or-unknown series count as evidence that a bucket's
            // daily series is published. Per-minute/per-user series never do.
            if (IsDailyOrUnknownLimitName(limitName))
                observed[ObservedKey(quotaMetric, limitName)] =
                    new GoogleQuotaObservedSeries(quotaMetric, limitName, metricType);

            if (!series.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array)
                continue;

            long sum = 0;
            var anyPoint = false;
            DateTimeOffset? seriesLatest = null;
            foreach (var point in points.EnumerateArray())
            {
                var value = GetPointValue(point);
                if (value is null) continue;
                var pointStart = ParseTimestamp(GetNestedString(point, "interval", "startTime"));
                var pointEnd = ParseTimestamp(GetNestedString(point, "interval", "endTime"));
                var asOf = pointEnd ?? pointStart ?? fallbackAsOf;
                if (asOf is null) continue;

                // A DELTA point belongs to the day its interval starts in.
                // End-only points use the end time, exclusive at the day start.
                if (pointStart is { } start)
                {
                    if (windowStartUtc is { } windowStart && start < windowStart) continue;
                    if (windowEndUtc is { } windowEnd && start >= windowEnd) continue;
                }
                else if (pointEnd is { } end)
                {
                    if (windowStartUtc is { } windowStart && end <= windowStart) continue;
                    if (windowEndUtc is { } windowEnd && end > windowEnd) continue;
                }

                sum = SafeAdd(sum, value.Value);
                anyPoint = true;
                if (seriesLatest is null || asOf > seriesLatest) seriesLatest = asOf;
                if (latest is null || asOf > latest) latest = asOf;
            }

            if (!anyPoint) continue;
            MergeUsage(samples, new GoogleQuotaUsageSample(
                quotaMetric,
                sum,
                seriesLatest ?? fallbackAsOf ?? DateTimeOffset.UtcNow,
                metricType,
                limitName));
        }

        return new(samples.Values.ToList(), anyValidSeries, latest, null, observed.Values.ToList());
    }

    public static (IReadOnlyList<GoogleQuotaLimit> Limits, string? NextPageToken) ParseServiceUsageLimitsPage(string json)
    {
        var limits = new List<GoogleQuotaLimit>();
        if (string.IsNullOrWhiteSpace(json)) return (limits, null);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("metrics", out var metrics) || metrics.ValueKind != JsonValueKind.Array)
            return (limits, GetString(root, "nextPageToken"));

        foreach (var metricNode in metrics.EnumerateArray())
        {
            var quotaMetric = GetString(metricNode, "metric");
            if (string.IsNullOrWhiteSpace(quotaMetric)) continue;
            var displayName = GetString(metricNode, "displayName");
            if (!metricNode.TryGetProperty("consumerQuotaLimits", out var limitsArray)
                || limitsArray.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var limitNode in limitsArray.EnumerateArray())
            {
                var unit = GetString(limitNode, "unit");
                if (!IsDailyUnit(unit)) continue;
                var limitName = ExtractLimitName(GetString(limitNode, "name")) ?? displayName;
                if (!limitNode.TryGetProperty("quotaBuckets", out var buckets)
                    || buckets.ValueKind != JsonValueKind.Array)
                    continue;

                var selected = SelectProjectBucketLimit(buckets);
                if (selected is null) continue;
                limits.Add(new GoogleQuotaLimit(
                    quotaMetric,
                    displayName,
                    limitName,
                    UnitForMetric(unit),
                    selected,
                    "service-usage",
                    null));
            }
        }

        return (limits, GetString(root, "nextPageToken"));
    }

    public static IReadOnlyList<GoogleQuotaLimit> ParseMonitoringLimits(string json)
    {
        var byMetric = new Dictionary<string, GoogleQuotaLimit>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<GoogleQuotaLimit>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("timeSeries", out var seriesArray)
            || seriesArray.ValueKind != JsonValueKind.Array)
            return Array.Empty<GoogleQuotaLimit>();

        foreach (var series in seriesArray.EnumerateArray())
        {
            var metricType = GetNestedString(series, "metric", "type");
            if (!string.Equals(metricType, LimitMetric, StringComparison.Ordinal)) continue;
            var quotaMetric = GetNestedString(series, "metric", "labels", "quota_metric");
            var limitName = GetNestedString(series, "metric", "labels", "limit_name");
            var service = GetNestedString(series, "resource", "labels", "service");
            if (string.IsNullOrWhiteSpace(quotaMetric)) continue;
            if (!string.IsNullOrWhiteSpace(service) && !service.Equals(YouTubeService, StringComparison.OrdinalIgnoreCase))
                continue;
            // Unknown or non-daily limit names are not safe to treat as the
            // project's daily bucket.
            if (!IsDailyLimitName(limitName)) continue;
            if (!series.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array)
                continue;

            long? latestValue = null;
            DateTimeOffset? latestAsOf = null;
            foreach (var point in points.EnumerateArray())
            {
                var value = GetPointValue(point);
                var asOf = ParseTimestamp(GetNestedString(point, "interval", "endTime"));
                if (value is null || asOf is null) continue;
                if (latestAsOf is null || asOf >= latestAsOf)
                {
                    latestAsOf = asOf;
                    latestValue = value;
                }
            }
            if (latestValue is null or < 0) continue;
            var candidate = new GoogleQuotaLimit(
                quotaMetric,
                null,
                limitName,
                UnitForMetric(null),
                latestValue,
                "google-cloud-monitoring",
                "Limit came from Cloud Monitoring quota/limit; display name unavailable.");
            if (!byMetric.TryGetValue(quotaMetric, out var existing)
                || (candidate.Limit ?? 0) > (existing.Limit ?? 0))
                byMetric[quotaMetric] = candidate;
        }
        return byMetric.Values.ToList();
    }

    private static long? SelectProjectBucketLimit(JsonElement buckets)
    {
        var global = new List<long>();
        var scoped = new List<long>();
        foreach (var bucket in buckets.EnumerateArray())
        {
            var dimensions = bucket.TryGetProperty("dimensions", out var dims) ? dims : default;
            var isGlobal = dimensions.ValueKind is JsonValueKind.Undefined
                || (dimensions.ValueKind == JsonValueKind.Object && !dimensions.EnumerateObject().Any());
            var value = ParseLong(GetStringOrNumber(bucket, "effectiveLimit"))
                        ?? ParseLong(GetStringOrNumber(bucket, "defaultLimit"));
            if (value is null or < 0) continue;
            if (isGlobal) global.Add(value.Value);
            else scoped.Add(value.Value);
        }

        // A dimension-less bucket is the project-wide bucket. If there is no
        // global bucket, only a single scoped bucket is unambiguous; picking
        // the largest of several scoped buckets would invent a limit.
        if (global.Count == 1) return global[0];
        if (global.Count == 0 && scoped.Count == 1) return scoped[0];
        return null;
    }

    private static void MergeUsage(Dictionary<string, GoogleQuotaUsageSample> samples, GoogleQuotaUsageSample sample)
    {
        var key = UsageKey(sample.QuotaMetric, sample.LimitName);
        if (!samples.TryGetValue(key, out var existing))
        {
            samples[key] = sample;
            return;
        }
        // Defensive across pages: same quota_metric + limit_name is one bucket.
        samples[key] = existing with
        {
            Units = SafeAdd(existing.Units, sample.Units),
            AsOfUtc = sample.AsOfUtc > existing.AsOfUtc ? sample.AsOfUtc : existing.AsOfUtc,
        };
    }

    private static string UsageKey(string quotaMetric, string? limitName)
        => quotaMetric + "\u001f" + (limitName ?? string.Empty);

    private static string ObservedKey(string quotaMetric, string? limitName)
        => UsageKey(quotaMetric, limitName);

    internal static bool IsDailyUnit(string? unit)
    {
        if (string.IsNullOrWhiteSpace(unit)) return false;
        var value = unit.Trim().ToLowerInvariant();
        if (value.Contains("min") || value.Contains("hour") || value.Contains("second")) return false;
        return value.Contains("/d/") || value.StartsWith("1/d") || value.Contains("/day");
    }

    /// <summary>Strict: an unknown limit name is not proven daily.</summary>
    internal static bool IsDailyLimitName(string? limitName)
    {
        if (string.IsNullOrWhiteSpace(limitName)) return false;
        var value = limitName.Replace(" ", string.Empty).ToLowerInvariant();
        if (value.Contains("minute") || value.Contains("second") || value.Contains("hour")
            || value.Contains("user")) return false;
        return value.Contains("day") || value.Contains("daily");
    }

    /// <summary>For publication evidence only: an absent limit name is
    /// allowed, but clearly per-minute/per-user names are never evidence for a
    /// project daily bucket.</summary>
    internal static bool IsDailyOrUnknownLimitName(string? limitName)
        => string.IsNullOrWhiteSpace(limitName) || IsDailyLimitName(limitName);

    internal static bool IsClearlyNonDailyLimitName(string? limitName)
    {
        if (string.IsNullOrWhiteSpace(limitName)) return false;
        var value = limitName.Replace(" ", string.Empty).ToLowerInvariant();
        return value.Contains("minute") || value.Contains("second") || value.Contains("hour")
               || value.Contains("user");
    }

    public static string UnitForMetric(string? serviceUsageUnit)
        => string.IsNullOrWhiteSpace(serviceUsageUnit) ? "quota units/day" : serviceUsageUnit;

    private static string? ExtractLimitName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var marker = name.LastIndexOf("/limits/", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return null;
        var encoded = name[(marker + "/limits/".Length)..];
        try { return Uri.UnescapeDataString(encoded); }
        catch (UriFormatException) { return encoded; }
    }

    private static string? ParseNextPageToken(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return GetString(doc.RootElement, "nextPageToken");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetNestedString(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var part in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out var next))
                return null;
            current = next;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? GetStringOrNumber(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static long? GetPointValue(JsonElement point)
    {
        if (!point.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        var raw = GetStringOrNumber(value, "int64Value") ?? GetStringOrNumber(value, "doubleValue");
        if (raw is null) return null;
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return (long)Math.Round(d, MidpointRounding.AwayFromZero);
        return null;
    }

    private static long? ParseLong(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return (long)Math.Round(d, MidpointRounding.AwayFromZero);
        return null;
    }

    private static DateTimeOffset? ParseTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return parsed;
        return null;
    }

    private static long SafeAdd(long a, long b)
        => a > long.MaxValue - b ? long.MaxValue : a + b;
}
