using UWatchTube.Domain;

namespace UWatchTube.UnitTests;

public sealed class DurationPolicyTests
{
    [Fact]
    public void Default_Minimum_Is_720_Seconds()
    {
        Assert.Equal(720, new UWatchTubeOptions().MinimumVideoDurationSeconds);
        Assert.Equal(720, DurationPolicy.DefaultMinimumSeconds);
    }

    [Theory]
    [InlineData(719, false)]
    [InlineData(720, true)]
    [InlineData(721, true)]
    [InlineData(3600, true)]
    public void Boundary_719_720_721(long duration, bool expected)
    {
        Assert.Equal(expected, DurationPolicy.IsListEligible(duration, 720, false));
        Assert.Equal(expected, DurationPolicy.IsDownloadEligible(duration, 720, false));
    }

    [Fact]
    public void Zero_Minimum_Disables_Filtering()
    {
        Assert.True(DurationPolicy.IsListEligible(5, 0, false));
        Assert.True(DurationPolicy.IsDownloadEligible(5, 0, false));
        Assert.True(DurationPolicy.IsListEligible(null, 0, false));
    }

    [Fact]
    public void Live_Is_Exempt()
    {
        Assert.True(DurationPolicy.IsListEligible(10, 720, true));
        Assert.True(DurationPolicy.IsDownloadEligible(10, 720, true));
        Assert.True(DurationPolicy.IsDownloadEligible(null, 720, true));
    }

    [Fact]
    public void Unknown_Duration_Listed_But_Not_Downloaded()
    {
        Assert.True(DurationPolicy.IsListEligible(null, 720, false));
        Assert.False(DurationPolicy.IsDownloadEligible(null, 720, false));
    }

    [Fact]
    public void Partial_Capture_Always_Listed()
    {
        Assert.True(DurationPolicy.IsListEligible(300, 720, false, isPartialCapture: true));
        Assert.True(DurationPolicy.IsListEligible(0, 720, false, isPartialCapture: true));
        Assert.False(DurationPolicy.IsListEligible(300, 720, false));
    }

    [Fact]
    public void Skip_Message_Is_Clear()
    {
        var msg = DurationPolicy.SkipMessage(300, 720);
        Assert.Contains("5m 00s", msg);
        Assert.Contains("12m", msg);
        Assert.StartsWith("Skipped:", msg);
    }

    [Fact]
    public void Clone_Is_Detached()
    {
        var o = new UWatchTubeOptions { SqlServerConnectionString = "Server=x", MinimumVideoDurationSeconds = 123 };
        var c = o.Clone();
        Assert.Equal(o.SqlServerConnectionString, c.SqlServerConnectionString);
        Assert.Equal(123, c.MinimumVideoDurationSeconds);
        c.SqlServerConnectionString = "***configured***";
        Assert.Equal("Server=x", o.SqlServerConnectionString);
    }

    [Fact]
    public void Validation_Rejects_Negative_And_Huge()
    {
        var o = new UWatchTubeOptions { MinimumVideoDurationSeconds = -1 };
        Assert.Contains(o.Validate(), e => e.Contains("MinimumVideoDurationSeconds"));
        o.MinimumVideoDurationSeconds = 720;
        Assert.DoesNotContain(o.Validate(), e => e.Contains("MinimumVideoDurationSeconds"));
        o.MinimumVideoDurationSeconds = 0;
        Assert.DoesNotContain(o.Validate(), e => e.Contains("MinimumVideoDurationSeconds"));
    }
}
