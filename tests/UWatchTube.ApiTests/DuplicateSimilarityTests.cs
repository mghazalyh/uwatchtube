using UWatchTube.Domain;

namespace UWatchTube.ApiTests;

/// <summary>Cross-source duplicate scoring: trigram tolerance, duration
/// corroboration, and the calibration cases from the real library.</summary>
public sealed class DuplicateSimilarityTests
{
    private static string Text(params string[] words) => string.Join(" ", words);

    // Real-world shape: same episode, one transcript from YouTube captions,
    // one from Whisper (different opening filler + small wording drift).
    private static readonly string ReuploadA = Text(
        "all righty boys welcome back to the channel today s video the situationship",
        "trap you re going to love this one fellas the self awareness is not there",
        "at all and the comments keep proving it over and over again every single day",
        "so let us walk through the messages she sent him last week and why he",
        "should have seen it coming from a mile away honestly it is wild to watch");

    private static readonly string ReuploadB = Text(
        "oh right about it s a welcome back to the channel today s video the situationship",
        "trap you re going to love this one fellas the self awareness is not there",
        "at all and the comments keep proving it over and over again every single day",
        "so let us walk through the messages she sent him last week and why he",
        "should have seen it coming from a mile away honestly it is wild to watch");

    private static readonly string DifferentEpisode = Text(
        "welcome back to the show today we are discussing how divorce actually works",
        "for men in modern courts the statistics are brutal and nobody prepared you",
        "for the financial discovery process the lawyers the mediation and the final",
        "settlement numbers that arrive years later when you least expect them");

    [Fact]
    public void TrigramJaccard_SameEpisodeCrossSource_ScoresHigh()
    {
        var a = DuplicateSimilarity.WordGrams(ReuploadA);
        var b = DuplicateSimilarity.WordGrams(ReuploadB);
        var j = DuplicateSimilarity.Jaccard(a, b);
        Assert.True(j > 0.6, $"expected > 0.6, got {j:F3}");
    }

    [Fact]
    public void TrigramJaccard_DifferentEpisodes_ScoresNearZero()
    {
        var a = DuplicateSimilarity.WordGrams(ReuploadA);
        var b = DuplicateSimilarity.WordGrams(DifferentEpisode);
        Assert.True(DuplicateSimilarity.Jaccard(a, b) < 0.1);
    }

    [Fact]
    public void Decide_CrossSourceReuploadWithMatchingDuration_IsDuplicate()
    {
        var trigram = DuplicateSimilarity.Jaccard(
            DuplicateSimilarity.WordGrams(ReuploadA),
            DuplicateSimilarity.WordGrams(ReuploadB));
        // Real case: MinHash only 0.586, durations identical.
        var v = DuplicateSimilarity.Decide(minHashSimilarity: 0.586, trigramJaccard: trigram,
            durationRatio: 1.0, duplicateThreshold: 0.90, possibleThreshold: 0.80);
        Assert.Equal(DuplicateState.Duplicate, v.State);
        Assert.True(v.Corroborated);
    }

    [Fact]
    public void Decide_SameWordsButDifferentDuration_NotDuplicate()
    {
        // Same title/topic reused for a different episode: wording overlap is
        // low; even a moderate match must not classify without duration match.
        var v = DuplicateSimilarity.Decide(minHashSimilarity: 0.2, trigramJaccard: 0.5,
            durationRatio: 0.72, duplicateThreshold: 0.90, possibleThreshold: 0.80);
        Assert.Equal(DuplicateState.Unique, v.State);
    }

    [Fact]
    public void Decide_IdenticalSourceStillWinsOnMinHashAlone()
    {
        var v = DuplicateSimilarity.Decide(minHashSimilarity: 0.96, trigramJaccard: 0.0,
            durationRatio: 0.5, duplicateThreshold: 0.90, possibleThreshold: 0.80);
        Assert.Equal(DuplicateState.Duplicate, v.State);
    }

    [Fact]
    public void Decide_MidTrigramMatchingDuration_IsPossibleNotDuplicate()
    {
        var v = DuplicateSimilarity.Decide(minHashSimilarity: 0.3, trigramJaccard: 0.52,
            durationRatio: 0.98, duplicateThreshold: 0.90, possibleThreshold: 0.80);
        Assert.Equal(DuplicateState.PossibleDuplicate, v.State);
    }

    [Fact]
    public void DurationRatio_UnknownDurations_Neutral()
    {
        Assert.Equal(1.0, DuplicateSimilarity.DurationRatio(null, 1200));
        Assert.Equal(1.0, DuplicateSimilarity.DurationRatio(1200, null));
        Assert.Equal(0.5, DuplicateSimilarity.DurationRatio(600, 1200), precision: 3);
    }
}
