using System.Diagnostics;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>
/// Reads the real macOS mount table. SMB connectivity is checked with a TCP
/// connect to 445 — ICMP is never used as the source of truth.
/// </summary>
public sealed class SystemMountInfoProvider : IMountInfoProvider
{
    private static readonly Regex Line = new(
        @"^(?<src>.+?) on (?<mnt>.+?) \((?<opts>[^)]*)\)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public IReadOnlyList<MountEntry> GetMounts()
    {
        var list = new List<MountEntry>();
        try
        {
            var psi = new ProcessStartInfo("/sbin/mount")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi);
            if (p is null) return list;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                var m = Line.Match(line);
                if (!m.Success) continue;
                var src = m.Groups["src"].Value.Replace("\\040", " ", StringComparison.Ordinal);
                var mnt = m.Groups["mnt"].Value.Replace("\\040", " ", StringComparison.Ordinal);
                var opts = m.Groups["opts"].Value;
                var fs = opts.Split(',')[0].Trim();
                list.Add(new MountEntry(src, mnt, fs));
            }
        }
        catch
        {
            // Mount table unreadable: caller treats as no mounts (fail closed).
        }
        return list;
    }

    public bool IsSmbPortReachable(string host, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(host, 445);
            if (!task.Wait(timeout)) return false;
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Central source of truth for media storage availability. Fails closed: no
/// media write is permitted unless the configured NAS share is actually
/// mounted, its identity sentinel matches, and free space is sufficient.
/// </summary>
public sealed class StorageHealthService : IStorageHealth
{
    private readonly UWatchTubeOptions _opts;
    private readonly IMountInfoProvider _mounts;
    private readonly ILogger<StorageHealthService> _logger;
    private readonly object _gate = new();
    private readonly bool _requireNetwork;
    private readonly string _expectedMountRoot;
    private readonly string _expectedHost;

    private StorageHealthSnapshot _snapshot;
    private DateTimeOffset _lastCheck = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRecoverySpawn = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSmbProbe = DateTimeOffset.MinValue;
    private bool _smbReachable;
    private bool _degraded;
    private string? _degradedReason;
    private bool _verified;
    private DateTimeOffset? _verifiedAt;
    private string? _verifyError;
    private bool? _lastStreamOk;
    private DateTimeOffset? _lastStreamAt;
    private Process? _recoveryProcess;
    private DateTimeOffset? _lastHealthyAt;
    private DateTimeOffset? _lastAttemptAt;
    private int _attempts;
    private string? _lastError;

    public string MediaRoot { get; }
    public string TempRoot { get; }

    public event EventHandler<StorageHealthSnapshot>? Changed;

    public StorageHealthService(IOptions<UWatchTubeOptions> options, IMountInfoProvider mounts, ILogger<StorageHealthService> logger)
    {
        _opts = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _mounts = mounts ?? throw new ArgumentNullException(nameof(mounts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        MediaRoot = Path.GetFullPath(_opts.MediaRoot);
        TempRoot = Path.GetFullPath(_opts.TempRoot);
        _requireNetwork = _opts.StorageRequireNetworkMount ?? IsUnderVolumes(MediaRoot);
        (_expectedMountRoot, _expectedHost) = DeriveExpectedMount(MediaRoot);
        _snapshot = BuildSnapshot(StorageState.Unavailable, null, null, null, false, false, false, null, "not checked yet", DateTimeOffset.UtcNow);
    }

    public StorageHealthSnapshot Snapshot
    {
        get
        {
            lock (_gate) { return _snapshot; }
        }
    }

    public StorageVerificationSnapshot Verification
    {
        get
        {
            lock (_gate)
            {
                return new StorageVerificationSnapshot(_verified, _verifiedAt, _verifyError, _lastStreamOk, _lastStreamAt);
            }
        }
    }

    public void ReportVerification(bool ok, string detail)
    {
        lock (_gate)
        {
            _lastStreamAt = DateTimeOffset.UtcNow;
            _lastStreamOk = ok;
            if (ok)
            {
                _degraded = false;
                _degradedReason = null;
                _verified = true;
                _verifiedAt = _lastStreamAt;
                _verifyError = null;
            }
            else
            {
                _degraded = true;
                _degradedReason = detail;
                _verified = false;
                _verifyError = detail;
            }
        }
        Refresh(force: true);
    }

    public StorageHealthSnapshot Refresh(bool force = false)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!force && now - _lastCheck < TimeSpan.FromSeconds(2))
                return _snapshot;

            _lastCheck = now;
            var previous = _snapshot;
            var mounts = _mounts.GetMounts();
            MountEntry? covering = null;
            foreach (var m in mounts)
            {
                if (!Covers(m.MountPoint, MediaRoot)) continue;
                if (covering is null || m.MountPoint.Length > covering.MountPoint.Length) covering = m;
            }

            StorageState state;
            string? lastError = null;
            var sentinelOk = true;
            var identityOk = true;
            long? free = null;
            var smb = false;
            var strays = 0;

            if (covering is not null && covering.FileSystem.Equals("smbfs", StringComparison.OrdinalIgnoreCase))
            {
                smb = true; // a live smbfs mount proves SMB reachability
                var (expected, sentinelPath) = Sentinel(covering);
                var read = ReadSentinel(sentinelPath);
                if (read is null)
                {
                    try
                    {
                        File.WriteAllText(sentinelPath, expected);
                        sentinelOk = true;
                        _logger.LogInformation("Bootstrapped media-root sentinel {Path} after verified SMB mount", sentinelPath);
                    }
                    catch (Exception ex)
                    {
                        sentinelOk = false;
                        identityOk = false;
                        lastError = $"cannot write sentinel: {ex.Message}";
                    }
                }
                else if (!string.Equals(read.Trim(), expected, StringComparison.Ordinal))
                {
                    sentinelOk = false;
                    identityOk = false;
                    lastError = $"sentinel mismatch (found '{Trim(read)}', expected '{expected}')";
                }

                if (!_requireNetwork)
                {
                    // Explicitly disabled identity enforcement for this root.
                    sentinelOk = true;
                    identityOk = true;
                }

                free = TryFreeSpace(covering.MountPoint);
                if (identityOk && free is long f && f < (long)_opts.StorageMinimumFreeGb * 1024 * 1024 * 1024)
                {
                    state = StorageState.InsufficientSpace;
                    lastError = $"free space {f / (1024 * 1024 * 1024.0):F1} GB below minimum {_opts.StorageMinimumFreeGb} GB";
                }
                else if (identityOk)
                {
                    state = StorageState.Healthy;
                    _lastHealthyAt = now;
                    _attempts = 0;
                    _lastError = null;
                }
                else
                {
                    state = StorageState.IdentityMismatch;
                }
            }
            else if (_requireNetwork)
            {
                // Not mounted. The media root may still exist as a plain
                // directory on the boot disk — that is exactly the unsafe
                // fallback this service exists to prevent.
                if (Directory.Exists(MediaRoot))
                    strays = CountStrayMedia(MediaRoot);
                if (now - _lastSmbProbe > TimeSpan.FromSeconds(15))
                {
                    _lastSmbProbe = now;
                    smb = _mounts.IsSmbPortReachable(_expectedHost, TimeSpan.FromSeconds(1.5));
                    _smbReachable = smb;
                }
                else smb = _smbReachable;

                sentinelOk = false;
                identityOk = false;
                state = StorageState.MountMissing;
                lastError = smb
                    ? $"SMB reachable at {_expectedHost}:445 but share not mounted at {_expectedMountRoot}"
                    : $"SMB share not mounted at {_expectedMountRoot} (port 445 unreachable at {_expectedHost})";
            }
            else
            {
                try
                {
                    if (!Directory.Exists(MediaRoot)) Directory.CreateDirectory(MediaRoot);
                    state = StorageState.Healthy;
                    _lastHealthyAt = now;
                }
                catch (Exception ex)
                {
                    state = StorageState.Unavailable;
                    lastError = ex.Message;
                }
            }

            if (state == StorageState.Healthy && _degraded)
            {
                state = StorageState.Degraded;
                lastError = $"verification failed: {_degradedReason}";
            }
            _lastError = lastError;
            var nextRetry = state == StorageState.Healthy
                ? null
                : (DateTimeOffset?)now.AddSeconds(Math.Max(1, _opts.StorageRecoveryCooldownSeconds));
            _snapshot = BuildSnapshot(state, covering?.MountPoint, covering?.Source, covering?.FileSystem,
                covering?.FileSystem.Equals("smbfs", StringComparison.OrdinalIgnoreCase) ?? false,
                sentinelOk, identityOk, free, lastError, now, smb, strays, nextRetry);

            if (previous.State != _snapshot.State)
            {
                _logger.LogInformation(
                    "Storage state {State} (reason {Reason}) root={MediaRoot} mount={MountPoint} source={MountSource} fs={FileSystem} smb={Smb} free={Free} strays={Strays} attempts={Attempts}",
                    _snapshot.State, _snapshot.Reason, MediaRoot, _snapshot.MountPoint, _snapshot.MountSource,
                    _snapshot.FileSystem, smb, free, strays, _attempts);
                try { Changed?.Invoke(this, _snapshot); } catch { }
            }
            return _snapshot;
        }
    }

    public void EnsureWritable()
    {
        var s = Refresh(force: true);
        if (!s.IsWritable)
            throw new StorageUnavailableException(s.State, s.Reason,
                s.LastMountError ?? $"storage is {s.State} for {MediaRoot}");
    }

    public void RequestRecovery(string reason)
    {
        try
        {
            if (!_requireNetwork) return;
            if (string.IsNullOrWhiteSpace(_opts.StorageMountScript)) return;
            if (!File.Exists(_opts.StorageMountScript)) return;

            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (now - _lastRecoverySpawn < TimeSpan.FromSeconds(Math.Max(5, _opts.StorageRecoveryCooldownSeconds)))
                    return;
                if (_recoveryProcess is { HasExited: false }) return;
                _lastRecoverySpawn = now;
                _lastAttemptAt = now;
                _attempts++;
                var psi = new ProcessStartInfo("/bin/bash", $"\"{_opts.StorageMountScript}\" --once")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.OutputDataReceived += (_, _) => { };
                p.ErrorDataReceived += (_, _) => { };
                try
                {
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    _recoveryProcess = p;
                    _logger.LogInformation("Requested NAS recovery ({Reason}); attempt {Attempt}", reason, _attempts);
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _logger.LogWarning(ex, "Failed to spawn NAS recovery script");
                    p.Dispose();
                }
            }
        }
        catch
        {
            // Recovery signalling must never break a request or worker.
        }
    }

    private (string Expected, string SentinelPath) Sentinel(MountEntry covering)
    {
        var rel = MediaRoot.Length > covering.MountPoint.Length
            ? MediaRoot[covering.MountPoint.Length..].Trim('/', '\\')
            : string.Empty;
        var share = ShareIdentity(covering.Source);
        var expected = string.IsNullOrWhiteSpace(_opts.StorageRootIdentity)
            ? $"uwatchtube-media-root-v1|{share}|{rel}"
            : _opts.StorageRootIdentity.Trim();
        var path = Path.Combine(MediaRoot, _opts.StorageSentinelName);
        return (expected, path);
    }

    private static string ShareIdentity(string source)
    {
        // //user@host/share -> host/share
        var s = source;
        if (s.StartsWith("//", StringComparison.Ordinal)) s = s[2..];
        var slash = s.IndexOf('/');
        if (slash <= 0) return s;
        var hostPart = s[..slash];
        var share = s[(slash + 1)..];
        var at = hostPart.LastIndexOf('@');
        var host = at >= 0 ? hostPart[(at + 1)..] : hostPart;
        return $"{host}/{share}";
    }

    private static string? ReadSentinel(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch { return null; }
    }

    private static string Trim(string s) => s.Length > 120 ? s[..120] + "…" : s;

    private static bool IsUnderVolumes(string path) =>
        path.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase);

    private static (string MountRoot, string Host) DeriveExpectedMount(string mediaRoot)
    {
        if (!IsUnderVolumes(mediaRoot))
        {
            var root = Path.GetPathRoot(mediaRoot) ?? "/";
            return (root, "localhost");
        }
        var rest = mediaRoot["/Volumes/".Length..];
        var slash = rest.IndexOf('/');
        var volume = slash < 0 ? rest : rest[..slash];
        return ($"/Volumes/{volume}", volume);
    }

    private static bool Covers(string mountPoint, string path)
    {
        if (string.Equals(mountPoint, path, StringComparison.Ordinal)) return true;
        var prefix = mountPoint.EndsWith('/') ? mountPoint : mountPoint + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static long? TryFreeSpace(string path)
    {
        try { return new DriveInfo(path).AvailableFreeSpace; }
        catch { return null; }
    }

    private static int CountStrayMedia(string root)
    {
        try
        {
            int n = 0;
            foreach (var _ in Directory.EnumerateFiles(root, "video.mp4", SearchOption.AllDirectories))
            {
                if (++n >= 500) break;
            }
            return n;
        }
        catch { return 0; }
    }

    private StorageHealthSnapshot BuildSnapshot(
        StorageState state, string? mountPoint, string? source, string? fs, bool network,
        bool sentinelOk, bool identityOk, long? free, string? error, DateTimeOffset now,
        bool smb = false, int strays = 0, DateTimeOffset? next = null)
        => new(state, MediaRoot, mountPoint, source, fs, network,
            Path.Combine(MediaRoot, _opts.StorageSentinelName), sentinelOk, identityOk, free,
            _lastHealthyAt, _lastAttemptAt, _attempts, error, next, smb, strays, now);
}

/// <summary>
/// Continuous, independent recovery supervisor. Polls storage state, starts
/// remount recovery when needed, writes SystemEvents on transitions, and
/// wakes deferred jobs the moment the verified mount returns.
/// </summary>
public sealed class StorageHealthMonitorService : BackgroundService
{
    private readonly StorageHealthService _health;
    private readonly IStorageHealth _ihealth;
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<UWatchTubeOptions> _opts;
    private readonly ILogger<StorageHealthMonitorService> _logger;
    private StorageState _lastState = StorageState.Unavailable;

    public StorageHealthMonitorService(
        StorageHealthService health, IStorageHealth ihealth, IServiceScopeFactory scopes,
        IOptions<UWatchTubeOptions> opts, ILogger<StorageHealthMonitorService> logger)
    {
        _health = health;
        _ihealth = ihealth;
        _scopes = scopes;
        _opts = opts;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var period = TimeSpan.FromSeconds(Math.Clamp(_opts.Value.StorageHealthCheckSeconds, 1, 300));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var snap = _health.Refresh(force: true);
                if (snap.State != _lastState)
                {
                    await OnTransitionAsync(snap, stoppingToken);
                    _lastState = snap.State;
                }
                if (!snap.IsWritable)
                    _health.RequestRecovery(snap.Reason);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Storage health poll failed");
            }
            try { await Task.Delay(period, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task OnTransitionAsync(StorageHealthSnapshot snap, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var isRecovery = snap.State == StorageState.Healthy;
            var message = isRecovery
                ? $"NAS storage restored at {snap.MediaRoot} (free {Format(snap.FreeDiskBytes)})"
                : $"NAS storage {snap.State}: {snap.LastMountError}";
            db.SystemEvents.Add(new SystemEvent
            {
                Type = isRecovery ? "StorageRestored" : "StorageUnavailable",
                Level = isRecovery ? SystemEventLevel.Info : SystemEventLevel.Warning,
                Message = message.Length > 1024 ? message[..1024] : message,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            });
            if (isRecovery)
            {
                // Release jobs parked while storage was unavailable without
                // consuming their retry budget.
                var parked = await db.Jobs
                    .Where(j => j.Status == JobStatus.RetryWaiting
                        && j.LastError != null
                        && j.LastError.StartsWith("media_root_unavailable"))
                    .ToListAsync(ct);
                foreach (var j in parked)
                {
                    j.Status = JobStatus.Queued;
                    j.NextAttemptAtUtc = DateTimeOffset.UtcNow;
                    j.ProgressText = "Storage restored; resuming";
                }
                if (parked.Count > 0)
                {
                    _logger.LogInformation("Woke {Count} jobs parked during storage outage", parked.Count);
                    db.SystemEvents.Add(new SystemEvent
                    {
                        Type = "StorageResumed",
                        Level = SystemEventLevel.Info,
                        Message = $"Resumed {parked.Count} storage-waiting jobs",
                        CreatedAtUtc = DateTimeOffset.UtcNow,
                    });
                }
            }
            else
            {
                db.SystemEvents.Add(new SystemEvent
                {
                    Type = "StoragePaused",
                    Level = SystemEventLevel.Warning,
                    Message = "Downloads and media writes are paused until verified NAS storage returns",
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                });
            }
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist storage transition");
        }
    }

    private static string Format(long? bytes) =>
        bytes is null ? "unknown" : $"{bytes.Value / (1024.0 * 1024 * 1024):F1} GB";
}
