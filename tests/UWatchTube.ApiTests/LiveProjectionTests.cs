using UWatchTube.Api;
using UWatchTube.Domain;

namespace UWatchTube.ApiTests;

public sealed class LiveProjectionTests
{
    [Theory]
    [InlineData("Recording live (from start) 99.6% · 7.0MiB/s · ETA 00:12 · 110.5 MB", 115867648L)]
    [InlineData("Downloading 62.5% · 8.2MiB/s · ETA 00:31 · 421.0 MB / 680.0 MB", 441450496L)]
    [InlineData("Recording live: 4.9 MiB / 128.2 MiB · from start", 5138022L)]
    [InlineData("2.5 GB done", 2684354560L)]
    // yt-dlp heartbeats concurrent video/audio stream counters; report the max.
    [InlineData("Recording live (from start) 99.6% · 7.0MiB/s · ETA 00:12 · 193.5 MiB · 140: 11.4 MiB", 202899456L)]
    [InlineData("nothing yet", null)]
    [InlineData("Recording live (current point) 0.0% · 1.2MiB/s", null)]
    public void ParseRecordingBytes_Never_Leaks_Speed_As_Recorded_Bytes(string text, long? expected)
        => Assert.Equal(expected, LiveCaptureProjector.ParseRecordingBytes(text));

    private static LiveCaptureProjector Projector() => new(null!);

    private static Video LiveVideo() => new()
    {
        YouTubeVideoId = "livevid",
        Title = "Live",
        VideoType = VideoType.Live,
        LiveStatus = "is_live",
        ActualLiveStartAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(1),
        ActualLiveEndAtUtc = null,
    };

    private static Video EndedVideo() => new()
    {
        YouTubeVideoId = "endedvid",
        Title = "Ended",
        VideoType = VideoType.Live,
        LiveStatus = "was_live",
        ActualLiveStartAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(2),
        ActualLiveEndAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30),
    };

    // Regression: a RetryWaiting/Queued capture belonging to an ENDED video must
    // never project as "LIVE · RETRYING"/"QUEUED". That is what left the phone
    // showing a 2-hour retry countdown for a stream that was already over.
    [Fact]
    public void Ended_Video_With_RetryWaiting_Is_CaptureFailed_Not_Retrying()
    {
        var job = new Job
        {
            Type = JobType.RecordLiveStream,
            Status = JobStatus.RetryWaiting,
            AttemptCount = 1,
            MaxAttempts = 3,
            NextAttemptAtUtc = DateTimeOffset.UtcNow + TimeSpan.FromHours(2),
            ProgressText = "Retrying capture at 06:59:44 UTC",
            LastError = "Canceled",
        };
        var info = Projector().Compute(EndedVideo(), job);
        Assert.False(info.IsCurrentlyLive);
        Assert.Equal("CaptureFailed", info.CaptureState);
        Assert.Null(info.NextCaptureRetryAtUtc);
    }

    [Fact]
    public void Ended_Video_With_Queued_Capture_Is_CaptureFailed()
    {
        var job = new Job
        {
            Type = JobType.RecordLiveStream,
            Status = JobStatus.Queued,
            NextAttemptAtUtc = DateTimeOffset.UtcNow + TimeSpan.FromHours(2),
        };
        var info = Projector().Compute(EndedVideo(), job);
        Assert.Equal("CaptureFailed", info.CaptureState);
        Assert.Null(info.NextCaptureRetryAtUtc);
    }

    [Fact]
    public void Ended_Video_With_Canceled_Job_Is_Interrupted_Not_Live()
    {
        var job = new Job { Type = JobType.RecordLiveStream, Status = JobStatus.Canceled };
        var info = Projector().Compute(EndedVideo(), job);
        Assert.False(info.IsCurrentlyLive);
        Assert.Equal("CaptureInterrupted", info.CaptureState);
    }

    // A retry timer is only truthful for a stream that is independently confirmed
    // still live.
    [Fact]
    public void Live_Video_With_RetryWaiting_Still_Projects_Retrying()
    {
        var next = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30);
        var job = new Job
        {
            Type = JobType.RecordLiveStream,
            Status = JobStatus.RetryWaiting,
            AttemptCount = 1,
            NextAttemptAtUtc = next,
            LastError = "No video formats found!",
        };
        var info = Projector().Compute(LiveVideo(), job);
        Assert.True(info.IsCurrentlyLive);
        Assert.Equal("CaptureRetrying", info.CaptureState);
        Assert.Equal(next, info.NextCaptureRetryAtUtc);
    }

    [Fact]
    public void Ended_Video_With_Real_End_Timestamp_Is_Not_Live()
    {
        var v = EndedVideo();
        Assert.False(LiveCaptureProjector.IsLive(v));
        // A start time alone (no end time) is still considered live.
        Assert.True(LiveCaptureProjector.IsLive(LiveVideo()));
    }
}
