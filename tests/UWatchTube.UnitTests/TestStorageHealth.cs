using UWatchTube.Application;

namespace UWatchTube.UnitTests;

/// <summary>Minimal healthy storage gate for unit tests that exercise path and
/// file logic but do not need the real NAS supervisor.</summary>
internal sealed class TestStorageHealth : IStorageHealth
{
    public TestStorageHealth(string? mediaRoot = null, string? tempRoot = null)
    {
        MediaRoot = mediaRoot ?? Path.Combine(Path.GetTempPath(), "uwt-test-media");
        TempRoot = tempRoot ?? Path.Combine(Path.GetTempPath(), "uwt-test-temp");
        Snapshot = new StorageHealthSnapshot(
            State: StorageState.Healthy,
            MediaRoot: MediaRoot,
            MountPoint: MediaRoot,
            MountSource: "test",
            FileSystem: "test",
            IsNetworkMount: false,
            SentinelPath: null,
            SentinelOk: true,
            IdentityVerified: true,
            FreeDiskBytes: null,
            LastSuccessfulMountAt: null,
            LastMountAttemptAt: null,
            MountAttemptCount: 0,
            LastMountError: null,
            NextRetryAt: null,
            SmbPortReachable: true,
            StrayLocalEntries: 0,
            CheckedAt: DateTimeOffset.UtcNow);
    }

    public string MediaRoot { get; }
    public string TempRoot { get; }
    public StorageHealthSnapshot Snapshot { get; }
    public StorageVerificationSnapshot Verification { get; } = StorageVerificationSnapshot.Unknown;

    public StorageHealthSnapshot Refresh(bool force = false) => Snapshot;
    public void EnsureWritable() { }
    public void RequestRecovery(string reason) { }
    public void ReportVerification(bool ok, string detail) { }

    public event EventHandler<StorageHealthSnapshot>? Changed
    {
        add { }
        remove { }
    }
}
