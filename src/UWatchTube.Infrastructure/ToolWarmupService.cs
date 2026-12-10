using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UWatchTube.Application;

namespace UWatchTube.Infrastructure;

/// <summary>Keeps cached tool versions fresh off the request path. Tool
/// discovery must never run inside a diagnostics HTTP request.</summary>
public sealed class ToolWarmupService : BackgroundService
{
    private readonly IToolDiscovery _tools;
    private readonly ILogger<ToolWarmupService> _logger;

    public ToolWarmupService(IToolDiscovery tools, ILogger<ToolWarmupService> logger)
    {
        _tools = tools;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await _tools.RefreshAsync(stoppingToken); }
        catch (Exception ex) { _logger.LogDebug(ex, "initial tool warmup failed"); }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken); }
            catch (OperationCanceledException) { break; }
            try { await _tools.EnsureFreshAsync(TimeSpan.FromMinutes(30), stoppingToken); }
            catch (Exception ex) { _logger.LogDebug(ex, "periodic tool warmup failed"); }
        }
    }
}
