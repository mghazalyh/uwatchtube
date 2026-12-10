using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure.Quota;

/// <summary>Warms the cached Google quota snapshot off the request path. A
/// disabled/misconfigured project is a cheap no-op and never blocks startup.</summary>
public sealed class YouTubeQuotaRefreshService : BackgroundService
{
    private readonly IYouTubeQuotaService _quota;
    private readonly UWatchTubeOptions _options;
    private readonly ILogger<YouTubeQuotaRefreshService> _logger;

    public YouTubeQuotaRefreshService(
        IYouTubeQuotaService quota,
        IOptions<UWatchTubeOptions> options,
        ILogger<YouTubeQuotaRefreshService> logger)
    {
        _quota = quota ?? throw new ArgumentNullException(nameof(quota));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _quota.GetAsync(forceRefresh: true, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("YouTube quota scheduled refresh failed ({Type})", ex.GetType().Name);
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, _options.YouTubeQuotaRefreshMinutes)), stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
        }
    }
}
