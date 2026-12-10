using UWatchTube.Domain;

namespace UWatchTube.UnitTests;

public sealed class ChannelResolverTests
{
    [Theory]
    [InlineData("UC1234567890123456789012")]
    [InlineData("UC_x5XG1OV2iP6uZZ5FSM9Ttw")]
    public void Parses_ChannelId(string id)
    {
        var r = YouTubeChannelResolver.Parse(id);
        Assert.Equal(id, r.ChannelId);
        Assert.Equal("channelId", r.InputKind);
    }

    [Theory]
    [InlineData("@SomeChannel", "@SomeChannel")]
    [InlineData("https://www.youtube.com/@SomeChannel", "@SomeChannel")]
    [InlineData("https://www.youtube.com/channel/UC1234567890123456789012", "UC1234567890123456789012")]
    public void Parses_Handles_And_Urls(string input, string expected)
    {
        var r = YouTubeChannelResolver.Parse(input);
        Assert.True(r.ChannelId == expected || r.Handle == expected);
    }

    [Fact]
    public void Rejects_Empty() => Assert.Throws<ArgumentException>(() => YouTubeChannelResolver.Parse(""));

    [Fact]
    public void Rejects_NonYouTube_Url() => Assert.Throws<ArgumentException>(() => YouTubeChannelResolver.Parse("https://example.com/foo"));

    [Fact]
    public void UploadsPlaylist_Maps_UC_To_UU()
    {
        Assert.Equal("UU123", YouTubeChannelResolver.UploadsPlaylistIdFor("UC123"));
    }

    [Fact]
    public void Bare_Name_Treated_As_Handle()
    {
        var r = YouTubeChannelResolver.Parse("SomeChannel");
        Assert.Equal("@SomeChannel", r.Handle);
    }
}

public sealed class StoragePathTests
{
    [Fact]
    public void Video_Path_Uses_Ids()
    {
        var rel = StoragePaths.VideoRelativePath("UC123", "dQw4w9WgXcQ");
        Assert.Equal("UC123/dQw4w9WgXcQ/video.mp4", rel);
    }

    [Fact]
    public void Rejects_Path_Traversal()
    {
        Assert.Throws<ArgumentException>(() => StoragePaths.VideoRelativePath("../evil", "abc"));
        Assert.Throws<ArgumentException>(() => StoragePaths.NormalizeRelative("../evil/x"));
        Assert.ThrowsAny<Exception>(() => StoragePaths.ToAbsolute("/tmp/media", "../evil"));
    }

    [Fact]
    public void ToAbsolute_Stays_Under_Root()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var abs = StoragePaths.ToAbsolute(root, "UC1/vid1/video.mp4");
        Assert.StartsWith(root, abs);
    }

    [Fact]
    public void Sanitize_Filename_Replaces_Illegal()
    {
        var s = StoragePaths.SanitizeFileNameForStorage("a/b\\c:d*e?f", "fallback");
        Assert.DoesNotContain("/", s);
        Assert.DoesNotContain("\\", s);
    }

    [Fact]
    public void Caption_And_Thumbnail_Paths()
    {
        Assert.EndsWith("thumbnail.jpg", StoragePaths.ThumbnailRelativePath("UC1", "vid1"));
        Assert.EndsWith("captions.en.vtt", StoragePaths.CaptionRelativePath("UC1", "vid1", "en"));
    }
}

public sealed class ConfigValidationTests
{
    [Fact]
    public void Defaults_Are_Valid()
    {
        var opts = new UWatchTubeOptions();
        Assert.Empty(opts.Validate());
        Assert.Equal(4, opts.ScanIntervalHours);
        Assert.Equal(5, opts.LiveMonitorIntervalMinutes);
        Assert.Equal(2, opts.DownloadConcurrency);
        Assert.Equal(0.90, opts.DuplicateThreshold);
        Assert.Equal(0.80, opts.PossibleDuplicateThreshold);
        Assert.Equal(0.90, opts.MarkWatchedPercentage);
        Assert.Equal(30, opts.JobLogRetentionDays);
        Assert.Equal(8080, opts.HttpPort);
    }

    [Fact]
    public void Invalid_Thresholds_Fail()
    {
        var opts = new UWatchTubeOptions { DuplicateThreshold = 0.5, PossibleDuplicateThreshold = 0.6 };
        Assert.NotEmpty(opts.Validate());
    }
}

public sealed class ScanScheduleTests
{
    [Fact]
    public void Default_Interval_Is_4_Hours()
    {
        var opts = new UWatchTubeOptions();
        Assert.Equal(TimeSpan.FromHours(4), opts.ScanInterval);
    }

    [Fact]
    public void Changed_Interval_Takes_Effect()
    {
        var now = DateTimeOffset.UtcNow;
        var last = now - TimeSpan.FromHours(2);
        Assert.False(ScanSchedule.IsDue(last, TimeSpan.FromHours(4), now));
        Assert.True(ScanSchedule.IsDue(last, TimeSpan.FromHours(1), now));
        Assert.Equal(now, ScanSchedule.NextScanAt(last, TimeSpan.FromHours(1), now));
        var future = ScanSchedule.NextScanAt(last, TimeSpan.FromHours(4), now);
        Assert.True(future > now);
    }

    [Fact]
    public void CatchUp_Single_Scan_After_Restart()
    {
        var now = DateTimeOffset.UtcNow;
        var lasts = new DateTimeOffset?[] { now - TimeSpan.FromHours(10), now - TimeSpan.FromHours(20) };
        Assert.True(ScanSchedule.NeedsCatchUpScan(lasts, TimeSpan.FromHours(4), now));
        Assert.False(ScanSchedule.NeedsCatchUpScan(new DateTimeOffset?[] { now }, TimeSpan.FromHours(4), now));
    }
}

public sealed class JobPolicyTests
{
    [Fact]
    public void Retry_Delay_Is_Exponential()
    {
        var d1 = JobRetryPolicy.DelayForAttempt(1, TimeSpan.FromSeconds(30));
        var d2 = JobRetryPolicy.DelayForAttempt(2, TimeSpan.FromSeconds(30));
        var d3 = JobRetryPolicy.DelayForAttempt(3, TimeSpan.FromSeconds(30));
        Assert.True(d2 > d1);
        Assert.True(d3 > d2);
    }

    [Fact]
    public void Dedupe_Keys_Are_Stable()
    {
        var id = Guid.NewGuid();
        Assert.Equal($"scan-channel:{id:N}", JobDedupeKeys.ScanChannel(id));
        Assert.StartsWith("record-live:", JobDedupeKeys.RecordLive("abc123"));
        Assert.Equal("scan-all-channels", JobDedupeKeys.ScanAll());
    }
}

public sealed class PlaybackTests
{
    [Fact]
    public void Percentage_Calculation()
    {
        Assert.Equal(0.5, PlaybackProgressCalculator.Percentage(1200, 2400), 5);
        Assert.Equal(0, PlaybackProgressCalculator.Percentage(0, 0));
        Assert.Equal(1, PlaybackProgressCalculator.Percentage(9999, 100), 5);
    }

    [Fact]
    public void Watched_Threshold_90()
    {
        Assert.True(PlaybackProgressCalculator.IsCompleted(0.90, 0.90));
        Assert.False(PlaybackProgressCalculator.IsCompleted(0.89, 0.90));
    }

    [Fact]
    public void Clamp_Invalid_Positions()
    {
        Assert.Equal(0, PlaybackProgressCalculator.ClampPosition(-5, 100));
        Assert.Equal(100, PlaybackProgressCalculator.ClampPosition(500, 100));
        Assert.Equal(0, PlaybackProgressCalculator.ClampPosition(double.NaN, 100));
        Assert.Equal(0, PlaybackProgressCalculator.ClampPosition(10, 0));
    }
}
