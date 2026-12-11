namespace UWatchTube.Domain;

/// <summary>
/// Where a video sits in its broadcast lifecycle. Derived from YouTube
/// metadata (liveBroadcastContent / live_status + scheduled/actual times +
/// duration + availability) so the scanner, scheduler, API and download worker
/// all share one interpretation.
/// </summary>
public enum VideoLifecycle
{
    Unknown = 0,
    /// <summary>Normal published VOD with a known duration.</summary>
    Published = 1,
    /// <summary>Announced livestream/premiere; media does not exist yet.</summary>
    Scheduled = 2,
    /// <summary>Broadcasting right now.</summary>
    Live = 3,
    /// <summary>Finished broadcast whose replay media and final duration exist.</summary>
    CompletedReplay = 4,
    /// <summary>Finished (or start time passed) but replay media/duration not ready.</summary>
    ReplayPending = 5,
    /// <summary>Private, deleted, members-only: retrying forever is pointless.</summary>
    Unavailable = 6,
}

/// <summary>
/// What the download pipeline should do with a video right now. Explicit
/// outcomes keep "too short", "not broadcast yet" and "replay not ready"
/// separate so a zero duration is never mistaken for a short video.
/// </summary>
public enum DownloadEligibility
{
    Eligible = 0,
    ConfirmedShort = 1,
    DeferredScheduled = 2,
    DeferredLive = 3,
    DeferredReplayPending = 4,
    DeferredUnavailable = 5,
    AlreadyDownloaded = 6,
}

public sealed record VideoLifecycleInputs(
    string? LiveStatus,
    DateTimeOffset? ScheduledStartAtUtc,
    DateTimeOffset? ActualStartAtUtc,
    DateTimeOffset? ActualEndAtUtc,
    long? DurationSeconds,
    string? Availability,
    bool IsDownloaded);

/// <summary>
/// Pure lifecycle classification and download eligibility. No HTTP, no EF,
/// no I/O: the scanner, reconciler, API and download gate all call into this.
/// </summary>
public static class VideoLifecyclePolicy
{
    /// <summary>Availability values that mean "this will never become downloadable".</summary>
    public static bool IsPermanentlyUnavailable(string? availability)
    {
        if (string.IsNullOrWhiteSpace(availability)) return false;
        return availability.Trim().ToLowerInvariant() switch
        {
            "private" or "premium" or "subscriber_only" or "needs_auth"
                or "needs_subscription" or "deleted" or "removed" or "blocked" => true,
            _ => false,
        };
    }

    /// <summary>True while the broadcast is actually on air.</summary>
    public static bool IsOnAir(string? liveStatus, DateTimeOffset? actualStartAtUtc, DateTimeOffset? actualEndAtUtc)
    {
        if (actualStartAtUtc is not null && actualEndAtUtc is null) return true;
        var s = Normalize(liveStatus);
        return s is "live" or "is_live";
    }

    public static VideoLifecycle Classify(VideoLifecycleInputs input, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (IsPermanentlyUnavailable(input.Availability)) return VideoLifecycle.Unavailable;

        var status = Normalize(input.LiveStatus);
        var duration = input.DurationSeconds is > 0 ? input.DurationSeconds : null;

        // Ended broadcasts: actual end wins, then the status string.
        var ended = input.ActualEndAtUtc is not null
                    || status is "was_live" or "post_live" or "was_post_live";
        if (ended)
            return duration is not null ? VideoLifecycle.CompletedReplay : VideoLifecycle.ReplayPending;

        if (IsOnAir(input.LiveStatus, input.ActualStartAtUtc, input.ActualEndAtUtc))
            return VideoLifecycle.Live;

        // Announced but never aired.
        if (status is "upcoming" or "is_upcoming")
            return VideoLifecycle.Scheduled;
        if (input.ScheduledStartAtUtc is not null && input.ActualStartAtUtc is null
            && input.ScheduledStartAtUtc.Value > now.AddHours(-6))
            return VideoLifecycle.Scheduled;

        // Scheduled start has passed with no start/end markers and no replay
        // duration: the broadcast may be over but YouTube has not published the
        // replay yet. Never treat that as a short video.
        if (input.ScheduledStartAtUtc is not null && input.ActualStartAtUtc is null
            && duration is null)
            return VideoLifecycle.ReplayPending;

        // Normal uploads.
        return duration is not null ? VideoLifecycle.Published : VideoLifecycle.Unknown;
    }

    public static DownloadEligibility Evaluate(VideoLifecycle lifecycle, long? durationSeconds, int minimumSeconds, bool downloaded)
    {
        if (downloaded) return DownloadEligibility.AlreadyDownloaded;

        switch (lifecycle)
        {
            case VideoLifecycle.Unavailable:
                return DownloadEligibility.DeferredUnavailable;
            case VideoLifecycle.Scheduled:
                return DownloadEligibility.DeferredScheduled;
            case VideoLifecycle.Live:
                return DownloadEligibility.DeferredLive;
            case VideoLifecycle.ReplayPending:
            case VideoLifecycle.Unknown:
                // Duration unresolved: ask the provider again later. Never "short".
                return DownloadEligibility.DeferredReplayPending;
        }

        // Published or CompletedReplay: the minimum-duration policy applies.
        if (minimumSeconds <= 0) return DownloadEligibility.Eligible;
        if (durationSeconds is null or <= 0) return DownloadEligibility.DeferredReplayPending;
        return durationSeconds.Value >= minimumSeconds
            ? DownloadEligibility.Eligible
            : DownloadEligibility.ConfirmedShort;
    }

    /// <summary>
    /// Next metadata refresh delay for a deferred video. Bounded exponential
    /// growth: repeated scans/restarts cannot spin the provider, and after
    /// <see cref="MaxRefreshAttempts"/> the video is left alone.
    /// </summary>
    public static TimeSpan RefreshBackoff(DownloadEligibility outcome, int attempts)
    {
        var baseMinutes = outcome switch
        {
            DownloadEligibility.DeferredScheduled => 15,
            DownloadEligibility.DeferredLive => 15,
            DownloadEligibility.DeferredReplayPending => 5,
            DownloadEligibility.DeferredUnavailable => 360,
            _ => 0,
        };
        if (baseMinutes == 0) return TimeSpan.Zero;
        var step = Math.Clamp(attempts, 1, 5);
        return TimeSpan.FromMinutes(baseMinutes * step);
    }

    public const int MaxRefreshAttempts = 8;

    public static bool IsResolved(VideoLifecycle lifecycle)
        => lifecycle is VideoLifecycle.Published or VideoLifecycle.CompletedReplay or VideoLifecycle.Unavailable;

    /// <summary>Human-readable reason used in logs and job deferrals.</summary>
    public static string Describe(DownloadEligibility outcome, VideoLifecycle lifecycle, long? duration, int minimumSeconds)
        => outcome switch
        {
            DownloadEligibility.Eligible => $"eligible ({lifecycle}, {duration}s)",
            DownloadEligibility.ConfirmedShort => $"confirmed short ({duration}s < {minimumSeconds}s)",
            DownloadEligibility.DeferredScheduled => $"deferred: broadcast scheduled ({lifecycle})",
            DownloadEligibility.DeferredLive => $"deferred: broadcast live ({lifecycle})",
            DownloadEligibility.DeferredReplayPending => $"deferred: replay/duration not ready ({lifecycle}, {duration?.ToString() ?? "unknown"}s)",
            DownloadEligibility.DeferredUnavailable => $"deferred: unavailable ({lifecycle})",
            DownloadEligibility.AlreadyDownloaded => "already downloaded",
            _ => outcome.ToString(),
        };

    private static string Normalize(string? liveStatus)
        => string.IsNullOrWhiteSpace(liveStatus) ? string.Empty : liveStatus.Trim().ToLowerInvariant();
}
