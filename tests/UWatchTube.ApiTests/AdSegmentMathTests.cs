using UWatchTube.Domain;

namespace UWatchTube.ApiTests;

/// <summary>Repeat-read ad detection math: VTT parsing, repeat spans with
/// timestamps, short-repeat rejection, gap bridging.</summary>
public sealed class AdSegmentMathTests
{
    private static string Vtt(params (double s, double e, string t)[] cues)
    {
        static string Ts(double s)
        {
            var h = (int)(s / 3600);
            var m = (int)((s % 3600) / 60);
            var sec = s % 60;
            return $"{h:00}:{m:00}:{sec:00.000}";
        }
        return "WEBVTT\n\n" + string.Join("\n\n",
            cues.Select((c, i) => $"{i + 1}\n{Ts(c.s)} --> {Ts(c.e)}\n{c.t}"));
    }

    // A 40s sponsor read, worded to survive normalization.
    private static readonly (double s, double e, string t)[] SponsorBlock =
    [
        (100, 105, "This video is brought to you by brilliant razors"),
        (105, 110, "delivered straight to your front door every month"),
        (110, 115, "click the link in the description for twenty percent"),
        (115, 120, "off your very first luxury shaving experience today"),
        (120, 125, "brilliant razors are precision engineered in germany"),
        (125, 130, "with diamond coated blades that never pull or tug"),
        (130, 135, "subscribe now and never buy drugstore razors again"),
        (135, 140, "anyway back to the main topic of todays video"),
    ];

    private static HashSet<string> HistoryOf(params (double s, double e, string t)[] cues)
    {
        var text = string.Join(" ", cues.Select(c => c.t));
        var words = TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(text));
        return AdSegmentMath.ShingleSet(words);
    }

    [Fact]
    public void ParseVttCues_ReadsTimestamps()
    {
        var cues = AdSegmentMath.ParseVttCues(Vtt((61.5, 64.25, "hello world")));
        var c = Assert.Single(cues);
        Assert.Equal(61.5, c.StartSeconds, precision: 3);
        Assert.Equal(64.25, c.EndSeconds, precision: 3);
        Assert.Equal("hello world", c.Text);
    }

    [Fact]
    public void FindRepeatSpans_FindsSponsorBlockWithTimestamps()
    {
        var history = HistoryOf(SponsorBlock);
        // Same read, shifted in time, inside a longer video.
        var cues = AdSegmentMath.ParseVttCues(Vtt(
            (0, 5, "welcome back to the channel everyone"),
            (200, 205, "This video is brought to you by brilliant razors"),
            (205, 210, "delivered straight to your front door every month"),
            (210, 215, "click the link in the description for twenty percent"),
            (215, 220, "off your very first luxury shaving experience today"),
            (220, 225, "brilliant razors are precision engineered in germany"),
            (225, 230, "with diamond coated blades that never pull or tug"),
            (230, 235, "subscribe now and never buy drugstore razors again"),
            (235, 240, "anyway back to the main topic of todays video"),
            (240, 245, "and that concludes our discussion for today")));
        var spans = AdSegmentMath.FindRepeatSpans(cues, history);
        var span = Assert.Single(spans);
        Assert.InRange(span.StartSeconds, 195, 200); // 200 minus pad
        Assert.InRange(span.EndSeconds, 240, 245);   // 240 plus pad
        Assert.True(span.Density > 0.8);
    }

    [Fact]
    public void FindRepeatSpans_RejectsShortRepeats()
    {
        // Greeting recurs but spans < 20s: not an ad read.
        var history = HistoryOf([(0, 5, "welcome back to the channel everyone lets begin")]);
        var cues = AdSegmentMath.ParseVttCues(Vtt(
            (0, 5, "hello and welcome"),
            (500, 505, "welcome back to the channel everyone lets begin"),
            (505, 510, "today we discuss markets")));
        Assert.Empty(AdSegmentMath.FindRepeatSpans(cues, history));
    }

    [Fact]
    public void FindRepeatSpans_BridgesSmallTranscriptionGaps()
    {
        var history = HistoryOf(SponsorBlock);
        // One cue mistranscribed mid-read (gap < 5s): still one span.
        var cues = AdSegmentMath.ParseVttCues(Vtt(
            (200, 205, "This video is brought to you by brilliant razors"),
            (205, 210, "delivered straight to your front door every month"),
            (210, 212, "completely different gibberish words here"),
            (212, 220, "off your very first luxury shaving experience today"),
            (220, 228, "brilliant razors are precision engineered in germany"),
            (228, 236, "with diamond coated blades that never pull or tug"),
            (236, 244, "subscribe now and never buy drugstore razors again")));
        var spans = AdSegmentMath.FindRepeatSpans(cues, history);
        Assert.Single(spans);
    }

    [Fact]
    public void FindRepeatSpans_EmptyHistoryFindsNothing()
    {
        var cues = AdSegmentMath.ParseVttCues(Vtt(SponsorBlock));
        Assert.Empty(AdSegmentMath.FindRepeatSpans(cues, new HashSet<string>()));
    }
}
