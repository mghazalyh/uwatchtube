using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>
/// Post-restore verification gate. A mounted share is not HEALTHY until a
/// known NAS-backed media object actually streams through the real API with
/// an HTTP Range request. Failures move storage to Degraded (reads stay
/// available, writes/downloads are blocked) and are surfaced to the
/// independent monitor, which alerts.
/// </summary>
public sealed class StorageRecoveryVerifier : BackgroundService
{
    private readonly IStorageHealth _health;
    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IOptions<UWatchTubeOptions> _opts;
    private readonly ILogger<StorageRecoveryVerifier> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private StorageState _lastState = StorageState.Unavailable;
    private DateTimeOffset _lastVerified = DateTimeOffset.MinValue;
    private bool _lastOk;
    private string _lastDetail = "not run";

    public StorageRecoveryVerifier(
        IStorageHealth health,
        IServiceScopeFactory scopes,
        IHttpClientFactory httpFactory,
        IOptions<UWatchTubeOptions> opts,
        ILogger<StorageRecoveryVerifier> logger)
    {
        _health = health;
        _scopes = scopes;
        _httpFactory = httpFactory;
        _opts = opts;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var snap = _health.Refresh();
                var restored = snap.State == StorageState.Healthy && _lastState != StorageState.Healthy;
                var due = DateTimeOffset.UtcNow - _lastVerified > TimeSpan.FromMinutes(10);
                var degradedRetry = snap.State == StorageState.Degraded;
                if ((restored || due || degradedRetry) && !ct.IsCancellationRequested)
                    await VerifyAsync(restored, ct);
                _lastState = snap.State;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Storage verification loop failed");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(20), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>On-demand verification used by the Diagnostics probe action.
    /// Bounded by the caller's cancellation token.</summary>
    public async Task<(bool Ok, string Detail)> ProbeNowAsync(CancellationToken ct)
    {
        await VerifyAsync(false, ct);
        return (_lastOk, _lastDetail);
    }

    private async Task VerifyAsync(bool afterRestore, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return;
        try
        {
            var snap = _health.Refresh(force: true);
            if (snap.State is not (StorageState.Healthy or StorageState.Degraded))
                return;

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();

            var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
            var (videoId, path, length, prefix) = await FindMediaFixtureAsync(db, storage.MediaRoot, ct);
            if (videoId is null)
            {
                // Empty library: mount + sentinel identity is the strongest
                // available gate. Do not claim a stream test that did not run.
                await RecordAsync(db, afterRestore, true, false, "no downloaded media fixture; sentinel-only verification", ct);
                _health.ReportVerification(true, "sentinel-only (no media fixture)");
                _lastVerified = DateTimeOffset.UtcNow;
                _lastOk = true;
                _lastDetail = "sentinel-only (no media fixture)";
                return;
            }

            var baseUrl = $"http://127.0.0.1:{_opts.Value.HttpPort}";
            var url = $"{baseUrl}/api/v1/videos/{videoId}/stream";
            var http = _httpFactory.CreateClient("storage-verify");
            http.Timeout = TimeSpan.FromSeconds(20);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
            using var res = await http.SendAsync(req, ct);
            var body = await res.Content.ReadAsByteArrayAsync(ct);
            var range = res.Content.Headers.ContentRange?.ToString() ?? "";
            var ok = res.StatusCode == System.Net.HttpStatusCode.PartialContent
                     && body.Length == 2
                     && range.EndsWith($"/{length}", StringComparison.Ordinal)
                     && prefix is { Length: 2 }
                     && body[0] == prefix[0] && body[1] == prefix[1];

            if (ok)
            {
                _logger.LogInformation("Storage verification passed for {Video} ({Length} bytes, {Range})", videoId, length, range);
                await RecordAsync(db, afterRestore, true, true, $"synthetic 206 ok ({length} bytes)", ct);
                const string dedupe = "verify-library";
                if (!await queue.HasActiveJobAsync(dedupe, ct))
                    await queue.EnqueueAsync(JobType.VerifyLibrary, -5, dedupe, null, null, null, 2, ct);
                _health.ReportVerification(true, "synthetic stream ok");
                _lastVerified = DateTimeOffset.UtcNow;
                _lastOk = true;
                _lastDetail = $"206 ok: {body.Length} bytes of {length}";
            }
            else
            {
                var detail = $"synthetic stream failed: status={(int)res.StatusCode} bytes={body.Length} range='{range}' expected={length}";
                _logger.LogWarning("Storage verification failed: {Detail}", detail);
                await RecordAsync(db, afterRestore, false, false, detail, ct);
                _health.ReportVerification(false, detail);
                _lastOk = false;
                _lastDetail = detail;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Storage verification threw");
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
                await RecordAsync(db, afterRestore, false, false, ex.Message, CancellationToken.None);
            }
            catch { }
            _health.ReportVerification(false, ex.Message);
            _lastOk = false;
            _lastDetail = ex.Message;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<(Guid? Id, string? Path, long Length, byte[]? Prefix)> FindMediaFixtureAsync(
        UWatchTubeDbContext db, string mediaRoot, CancellationToken ct)
    {
        var candidates = await db.Videos.AsNoTracking()
            .Where(v => v.IsDownloaded && v.RelativeVideoPath != null)
            .OrderByDescending(v => v.DownloadedAtUtc)
            .Take(8)
            .Select(v => new { v.Id, v.RelativeVideoPath })
            .ToListAsync(ct);
        foreach (var c in candidates)
        {
            try
            {
                var abs = StoragePaths.ToAbsolute(mediaRoot, c.RelativeVideoPath!);
                if (!File.Exists(abs)) continue;
                var info = new FileInfo(abs);
                if (info.Length <= 1) continue;
                var prefix = new byte[2];
                await using var fs = new FileStream(abs, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, true);
                var read = await fs.ReadAsync(prefix.AsMemory(0, 2), ct);
                if (read < 2) continue;
                return (c.Id, c.RelativeVideoPath, info.Length, prefix);
            }
            catch { }
        }
        return (null, null, 0, null);
    }

    private static async Task RecordAsync(UWatchTubeDbContext db, bool afterRestore, bool ok, bool streamRan, string detail, CancellationToken ct)
    {
        var msg = afterRestore
            ? (ok ? "Storage restored and verified" : "Storage restored but verification FAILED")
            : (ok ? "Storage verification passed" : "Storage verification FAILED");
        db.SystemEvents.Add(new SystemEvent
        {
            Type = ok ? "StorageRecoveryVerified" : "StorageRecoveryVerificationFailed",
            Level = ok ? SystemEventLevel.Info : SystemEventLevel.Error,
            Message = $"{msg}: {detail}".Length > 1024 ? $"{msg}: {detail}"[..1024] : $"{msg}: {detail}",
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
    }
}
