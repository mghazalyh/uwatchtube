namespace UWatchTube.Application;

/// <summary>
/// Precise storage lifecycle. "Healthy" is the only state in which media
/// writes are allowed. Every other state is recoverable and the supervisor
/// keeps retrying.
/// </summary>
public enum StorageState
{
    Healthy = 0,
    MountMissing = 1,
    Connecting = 2,
    Mounting = 3,
    Recovering = 4,
    Unavailable = 5,
    IdentityMismatch = 6,
    InsufficientSpace = 7,
    Degraded = 8,
}

public sealed record MountEntry(string Source, string MountPoint, string FileSystem);

public sealed record StorageVerificationSnapshot(
    bool Verified,
    DateTimeOffset? VerifiedAtUtc,
    string? LastError,
    bool? LastStreamOk,
    DateTimeOffset? LastStreamAtUtc)
{
    public static readonly StorageVerificationSnapshot Unknown = new(false, null, null, null, null);
}

public sealed record StorageHealthSnapshot(
    StorageState State,
    string MediaRoot,
    string? MountPoint,
    string? MountSource,
    string? FileSystem,
    bool IsNetworkMount,
    string? SentinelPath,
    bool SentinelOk,
    bool IdentityVerified,
    long? FreeDiskBytes,
    DateTimeOffset? LastSuccessfulMountAt,
    DateTimeOffset? LastMountAttemptAt,
    int MountAttemptCount,
    string? LastMountError,
    DateTimeOffset? NextRetryAt,
    bool SmbPortReachable,
    int StrayLocalEntries,
    DateTimeOffset CheckedAt)
{
    public bool IsWritable => State == StorageState.Healthy;

    /// <summary>Reads are still safe while degraded (mount present, but a
    /// verification gate failed). Writes remain blocked.</summary>
    public bool CanRead => State is StorageState.Healthy or StorageState.Degraded;

    /// <summary>Machine-readable reason used by DTOs and streaming responses.</summary>
    public string Reason => State switch
    {
        StorageState.Healthy => "available",
        StorageState.MountMissing => "nas_mount_missing",
        StorageState.Connecting => "nas_reconnecting",
        StorageState.Mounting => "nas_reconnecting",
        StorageState.Recovering => "nas_reconnecting",
        StorageState.IdentityMismatch => "nas_identity_mismatch",
        StorageState.InsufficientSpace => "nas_insufficient_space",
        StorageState.Degraded => "storage_degraded",
        _ => "nas_unavailable",
    };

    public bool IsTransientOutage => State is StorageState.MountMissing or StorageState.Connecting
        or StorageState.Mounting or StorageState.Recovering or StorageState.Unavailable;
}

public sealed class StorageUnavailableException : Exception
{
    public StorageState State { get; }
    public string Reason { get; }

    public StorageUnavailableException(StorageState state, string reason, string message)
        : base($"media_root_unavailable ({reason}): {message}")
    {
        State = state;
        Reason = reason;
    }
}

/// <summary>Inspected macOS mount table + SMB reachability. Abstracted so the
/// state machine is testable without touching the real NAS.</summary>
public interface IMountInfoProvider
{
    IReadOnlyList<MountEntry> GetMounts();
    bool IsSmbPortReachable(string host, TimeSpan timeout);
}

public interface IStorageHealth
{
    string MediaRoot { get; }
    string TempRoot { get; }
    StorageHealthSnapshot Snapshot { get; }
    StorageVerificationSnapshot Verification { get; }
    StorageHealthSnapshot Refresh(bool force = false);
    /// <summary>Throws <see cref="StorageUnavailableException"/> unless the
    /// verified network share is mounted and writable.</summary>
    void EnsureWritable();
    /// <summary>Signal the mount supervisor (debounced; safe to call from any
    /// request or worker). Never blocks and never throws.</summary>
    void RequestRecovery(string reason);
    /// <summary>Records the result of an end-to-end verification gate.
    /// A failure moves storage to Degraded (reads allowed, writes blocked)
    /// until a later verification succeeds.</summary>
    void ReportVerification(bool ok, string detail);
    /// <summary>Raised after a state transition (not on every poll).</summary>
    event EventHandler<StorageHealthSnapshot>? Changed;
}
