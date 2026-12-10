using UWatchTube.Application;

namespace UWatchTube.ApiTests;

internal sealed class MissingConfigQuotaTokenProvider : IGoogleQuotaTokenProvider
{
    public Task<GoogleQuotaTokenResult> GetAsync(CancellationToken ct = default)
        => Task.FromResult(new GoogleQuotaTokenResult(
            null, null,
            "Google Cloud project ID is not configured. Set UWatchTube:GoogleCloudProjectId or GOOGLE_CLOUD_PROJECT.",
            MissingConfig: true));
}

internal sealed class EmptyQuotaApi : IGoogleQuotaApi
{
    public Task<GoogleQuotaUsageResult> QueryUsageAsync(
        string projectId, string accessToken, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct = default)
        => Task.FromResult(new GoogleQuotaUsageResult(
            Array.Empty<GoogleQuotaUsageSample>(), false, null, "not configured"));

    public Task<GoogleQuotaLimitsResult> QueryLimitsAsync(
        string projectId, string accessToken, CancellationToken ct = default)
        => Task.FromResult(new GoogleQuotaLimitsResult(
            Array.Empty<GoogleQuotaLimit>(), "not configured"));
}
