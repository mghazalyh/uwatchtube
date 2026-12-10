namespace UWatchTube.Domain;

/// <summary>Pure selection rules for the channel-scoped media-retention sweep.</summary>
public static class MediaRetentionPolicy
{
    public static bool IsCurrentlyLive(Video v)
        => (v.LiveStatus is not null &&
            (v.LiveStatus.Equals("live", StringComparison.OrdinalIgnoreCase) ||
             v.LiveStatus.Equals("is_live", StringComparison.OrdinalIgnoreCase)))
           || (v.ActualLiveStartAtUtc is not null && v.ActualLiveEndAtUtc is null);

    public static bool IsEligible(Video v, DateTimeOffset cutoff, IReadOnlySet<string> channelIds)
    {
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(channelIds);
        return v.IsDownloaded
               && !string.IsNullOrWhiteSpace(v.RelativeVideoPath)
               && v.DownloadedAtUtc is not null
               && v.DownloadedAtUtc.Value < cutoff
               && v.Channel is not null
               && channelIds.Contains(v.Channel.YouTubeChannelId)
               && !IsCurrentlyLive(v);
    }
}
