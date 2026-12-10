using UWatchTube.Domain;

namespace UWatchTube.UnitTests;

public sealed class MediaRetentionPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 3, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = Now.AddDays(-30);
    private static readonly IReadOnlySet<string> Allowlist =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "UC_ALLOWED" };

    private static Video Video(DateTimeOffset downloadedAt, string channelId = "UC_ALLOWED")
        => new()
        {
            YouTubeVideoId = "vid",
            Title = "title",
            RelativeVideoPath = "UC_ALLOWED/vid/video.mp4",
            DownloadedAtUtc = downloadedAt,
            IsDownloaded = true,
            Channel = new Channel { YouTubeChannelId = channelId, Name = "channel" },
        };

    [Fact]
    public void Eligible_WhenOldAndAllowlisted()
        => Assert.True(MediaRetentionPolicy.IsEligible(Video(Cutoff.AddDays(-1)), Cutoff, Allowlist));

    [Fact]
    public void NotEligible_WhenNewerThanCutoff()
        => Assert.False(MediaRetentionPolicy.IsEligible(Video(Cutoff.AddDays(1)), Cutoff, Allowlist));

    [Fact]
    public void NotEligible_WhenExactlyAtCutoff()
        => Assert.False(MediaRetentionPolicy.IsEligible(Video(Cutoff), Cutoff, Allowlist));

    [Fact]
    public void NotEligible_WhenChannelNotAllowlisted()
        => Assert.False(MediaRetentionPolicy.IsEligible(Video(Cutoff.AddDays(-1), "UC_OTHER"), Cutoff, Allowlist));

    [Fact]
    public void NotEligible_WhenCurrentlyLive()
    {
        var v = Video(Cutoff.AddDays(-1));
        v.LiveStatus = "live";
        Assert.False(MediaRetentionPolicy.IsEligible(v, Cutoff, Allowlist));
    }

    [Fact]
    public void Eligible_WhenPartialCapture()
    {
        var v = Video(Cutoff.AddDays(-1));
        v.IsPartialCapture = true;
        Assert.True(MediaRetentionPolicy.IsEligible(v, Cutoff, Allowlist));
    }

    [Fact]
    public void IsCurrentlyLive_DetectsOpenActualLiveWindow()
    {
        var v = Video(Cutoff.AddDays(-1));
        v.ActualLiveStartAtUtc = Now.AddHours(-1);
        v.ActualLiveEndAtUtc = null;
        Assert.True(MediaRetentionPolicy.IsCurrentlyLive(v));
    }
}
