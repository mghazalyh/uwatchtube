using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.UnitTests;

public sealed class CaptionNormalizationTests
{
    [Fact]
    public void Vod_Backfill_Stands_Down_After_Recent_Success()
    {
        var now = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);
        // Complete video: never skip (early return handles it, helper agrees).
        Assert.False(JobDispatcher.ShouldSkipVodBackfill(true, false, now.AddHours(-1), now));
        // No prior success: proceed.
        Assert.False(JobDispatcher.ShouldSkipVodBackfill(false, false, null, now));
        // Success 1h ago, still incomplete: stand down.
        Assert.True(JobDispatcher.ShouldSkipVodBackfill(false, false, now.AddHours(-1), now));
        Assert.True(JobDispatcher.ShouldSkipVodBackfill(false, true, now.AddHours(-1), now));
        // Success 7h ago: backoff expired, proceed.
        Assert.False(JobDispatcher.ShouldSkipVodBackfill(false, false, now.AddHours(-7), now));
    }

    [Fact]
    public void Caption_Lang_Parsed_From_YtDlp_Filenames()
    {
        Assert.Equal("en", YtDlpService.ParseCaptionLang("/tmp/abc123.en.vtt"));
        Assert.Equal("en", YtDlpService.ParseCaptionLang("/tmp/abc123.en.auto.vtt"));
        Assert.Equal("ms", YtDlpService.ParseCaptionLang("/tmp/abc123.ms.vtt"));
        Assert.Equal("zh-Hant", YtDlpService.ParseCaptionLang("/tmp/abc123.zh-Hant.auto.vtt"));
        Assert.Equal("en", YtDlpService.ParseCaptionLang("/tmp/abc123.vtt"));
    }

    [Fact]
    public void Vtt_Parsing_Removes_Timestamps_And_Metadata()
    {
        var vtt = "WEBVTT\n\n00:00:00.000 --> 00:00:02.000\nHello world\n\n00:00:02.000 --> 00:00:04.000\nHello world\n\nNOTE comment\n";
        var text = TranscriptNormalizer.StripVttToText(vtt);
        Assert.Contains("Hello world", text);
        Assert.DoesNotContain("-->", text);
        Assert.DoesNotContain("WEBVTT", text);
        // Repeated auto-caption line deduped.
        Assert.Equal(1, text.Split('\n').Count(l => l.Contains("Hello world")));
    }

    [Fact]
    public void Normalization_Removes_Punctuation_And_Lowercases()
    {
        var a = TranscriptNormalizer.Normalize("Hello, WORLD! [Music] (applause)");
        var b = TranscriptNormalizer.Normalize("hello world");
        Assert.Equal(b, a);
        Assert.DoesNotContain("[", a);
    }

    [Fact]
    public void Same_Transcript_With_Punctuation_Is_Exact_Equivalent()
    {
        var t1 = "Hello, world! This is a test.";
        var t2 = "hello world this is a test";
        Assert.Equal(TranscriptNormalizer.Sha256Hex(TranscriptNormalizer.Normalize(t1)),
                     TranscriptNormalizer.Sha256Hex(TranscriptNormalizer.Normalize(t2)));
    }

    [Fact]
    public void Exact_Hash_Matching()
    {
        var norm = TranscriptNormalizer.Normalize("Some transcript text here");
        var hash = TranscriptNormalizer.Sha256Hex(norm);
        var decision = DuplicateDecider.DecideExact(hash, new[] { (Guid.NewGuid(), (string?)null), (Guid.NewGuid(), hash) });
        Assert.Equal(DuplicateState.Duplicate, decision.State);
        Assert.Equal(1.0, decision.Score);
    }

    [Fact]
    public void No_Captions_Yields_Empty()
    {
        Assert.Equal(string.Empty, TranscriptNormalizer.Normalize(null));
        Assert.Equal(string.Empty, TranscriptNormalizer.StripVttToText(null));
        Assert.Empty(TranscriptNormalizer.Tokenize(string.Empty));
    }
}

public sealed class MinHashTests
{
    private static string LongText(string seed, int words = 200)
    {
        var baseWords = new[] { "the", "quick", "brown", "fox", "jumps", "over", "lazy", "dog", "video", "transcript", "content", "about", "cooking", "recipe", "tutorial", "today", "we", "will", "learn", "how" };
        var rnd = new Random(seed.GetHashCode());
        return string.Join(" ", Enumerable.Range(0, words).Select(_ => baseWords[rnd.Next(baseWords.Length)]));
    }

    [Fact]
    public void Signature_Is_Deterministic()
    {
        var words = TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(LongText("a")));
        var s1 = MinHash.Signature(words);
        var s2 = MinHash.Signature(words);
        Assert.Equal(s1, s2);
        Assert.Equal(MinHash.DefaultComponents, s1.Length);
    }

    [Fact]
    public void Identical_Similarity_Is_One()
    {
        var words = TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(LongText("x")));
        var s = MinHash.Signature(words);
        Assert.Equal(1.0, MinHash.Similarity(s, s));
    }

    [Fact]
    public void Intro_Outro_Change_Still_Duplicate()
    {
        var core = LongText("core", 300);
        var coreWords = TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(core));
        // Simulate 60s intro/outro: prepend/append 80 distinct words each.
        var intro = string.Join(" ", Enumerable.Repeat("intro welcome subscribe channel", 20));
        var outro = string.Join(" ", Enumerable.Repeat("outro thanks goodbye subscribe", 20));
        var v1 = TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(core));
        var v2 = TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(intro + " " + core + " " + outro));
        var s1 = MinHash.Signature(v1);
        var s2 = MinHash.Signature(v2);
        var sim = MinHash.Similarity(s1, s2);
        // Edge trimming (5% each side) should keep similarity high for identical core.
        Assert.True(sim >= 0.80, $"Similarity {sim} should be high for same core with different intro/outro");
    }

    [Fact]
    public void Unrelated_Is_Unique()
    {
        var a = TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(string.Join(" ", Enumerable.Repeat("quantum physics equation particle", 60))));
        var b = TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(string.Join(" ", Enumerable.Repeat("cooking recipe pasta tomato garlic", 60))));
        var sim = MinHash.Similarity(MinHash.Signature(a), MinHash.Signature(b));
        Assert.True(sim < 0.80, $"Unrelated similarity {sim} should be low");
    }

    [Fact]
    public void Length_Filter_Rejects_Short_vs_Long()
    {
        Assert.False(MinHash.LengthCandidate(50, 500));
        Assert.True(MinHash.LengthCandidate(400, 500));
    }

    [Fact]
    public void Threshold_Classification()
    {
        Assert.Equal(DuplicateState.Duplicate, DuplicateClassification.Classify(0.95, 0.90, 0.80));
        Assert.Equal(DuplicateState.PossibleDuplicate, DuplicateClassification.Classify(0.85, 0.90, 0.80));
        Assert.Equal(DuplicateState.Unique, DuplicateClassification.Classify(0.5, 0.90, 0.80));
    }

    [Fact]
    public void Possible_Duplicate_Decision()
    {
        var d = DuplicateDecider.DecideNear(0.85, Guid.NewGuid(), 0.90, 0.80);
        Assert.Equal(DuplicateState.PossibleDuplicate, d.State);
        Assert.False(d.IsDuplicate);
    }
}

public sealed class MediaCompatibilityTests
{
    [Fact]
    public void H264_AAC_Needs_No_Transcode()
    {
        Assert.False(MediaCompatibility.NeedsTranscode(new MediaProbeInfo { VideoCodec = "h264", AudioCodec = "aac" }));
        Assert.False(MediaCompatibility.NeedsTranscode(new MediaProbeInfo { VideoCodec = "avc1.640028", AudioCodec = "mp4a.40.2" }));
    }

    [Fact]
    public void Incompatible_Codec_Needs_Transcode()
    {
        Assert.True(MediaCompatibility.NeedsTranscode(new MediaProbeInfo { VideoCodec = "vp8", AudioCodec = "vorbis" }));
        Assert.True(MediaCompatibility.NeedsTranscode(null));
    }
}

public sealed class YtDlpParsingTests
{
    [Fact]
    public void Parses_Machine_Template_Progress()
    {
        var line = "62.5%|421000000|680000000|8.2MiB/s|00:31|abc123";
        var p = YtDlpService_Internals.ParseForTest(line);
        Assert.NotNull(p);
        Assert.Equal(62.5, p!.Percent, 1);
        Assert.Equal(421000000, p.DownloadedBytes);
        Assert.Equal(680000000, p.TotalBytes);
    }

    [Fact]
    public void Rejects_Human_Only_Dependence()
    {
        // Malformed human output without numbers returns null rather than throwing.
        Assert.Null(YtDlpService_Internals.ParseForTest("downloading..."));
    }

    [Fact]
    public void Permanent_Errors_Detected()
    {
        Assert.True(YtDlpService_Internals.IsPermanentForTest("ERROR: Private video"));
        Assert.False(YtDlpService_Internals.IsPermanentForTest("ERROR: unable to download: network timeout"));
        // 403 must NOT be permanent: downloader must retry other player clients.
        Assert.False(YtDlpService_Internals.IsPermanentForTest("ERROR: unable to download video data: HTTP Error 403: Forbidden"));
        // Members-only can never be fetched with our access: permanent.
        Assert.True(YtDlpService_Internals.IsPermanentForTest("ERROR: [youtube] xyz: Join this channel to get access to members-only content like this video"));
        // Age-gated videos are likewise never fetchable without login.
        Assert.True(YtDlpService_Internals.IsPermanentForTest("ERROR: [youtube] xyz: Sign in to confirm your age. Use --cookies-from-browser or --cookies for the authentication."));
    }

    [Fact]
    public void Http403_Is_Transient_For_Job_Retry()
    {
        Assert.True(JobDispatcher.IsTransient(new InvalidOperationException("ERROR: unable to download video data: HTTP Error 403: Forbidden")));
        Assert.True(JobDispatcher.IsTransient(new HttpRequestException("transient 500")));
        Assert.False(JobDispatcher.IsTransient(new InvalidOperationException("Private video")));
        Assert.False(JobDispatcher.IsTransient(new OperationCanceledException()));
    }

    [Fact]
    public void Progress_Text_Omits_NA_Speed_And_Eta()
    {
        var na = new DownloadProgress(100, 64547037, 64547037, "NA", "NA", "vid1");
        Assert.Equal("Downloading 100.0% · 61.6 MB / 61.6 MB", YtDlpService.FormatProgressText(na));
        var full = new DownloadProgress(62.5, 421000000, 680000000, "8.2MiB/s", "00:31", "vid1");
        var text = YtDlpService.FormatProgressText(full);
        Assert.Contains("62.5%", text);
        Assert.Contains("8.2MiB/s", text);
        Assert.Contains("00:31", text);
        Assert.DoesNotContain("NA", text);
    }

    [Fact]
    public void Live_Progress_Shows_Downloaded_Bytes_Without_Total()
    {
        var live = new DownloadProgress(0, 13107200, null, "1.2MiB/s", "NA", "jhoe1acwk0E");
        var text = YtDlpService.FormatProgressText(live, "Recording live (from start)");
        Assert.Contains("Recording live (from start) 0.0%", text);
        Assert.Contains("12.5 MB", text);
        Assert.DoesNotContain(" / ", text);
        Assert.DoesNotContain("NA", text);
    }

    [Fact]
    public void Live_FromStart_Progress_With_FileIndex_Prefix_Parses()
    {
        // yt-dlp prefixes concurrent DASH fragment progress with "<fileIndex>: ".
        var p = YtDlpService_Internals.ParseForTest("2:   0.0%|1024|NA|NA|NA|jhoe1acwk0E");
        Assert.NotNull(p);
        Assert.Equal(0, (int)p!.Percent);
        Assert.Equal(1024, p.DownloadedBytes);
        Assert.Null(p.TotalBytes);
        var p2 = YtDlpService_Internals.ParseForTest("1:  12.5%|12582912|NA|4.2MiB/s|1:23|jhoe1acwk0E");
        Assert.NotNull(p2);
        Assert.Equal(12.5, p2!.Percent, precision: 1);
        Assert.Equal(12582912, p2.DownloadedBytes);
    }
}

public static class YtDlpService_Internals
{
    public static DownloadProgress? ParseForTest(string line)
        => YtDlpService.ParseProgressLine(line);
    public static bool IsPermanentForTest(string err) => YtDlpService.IsPermanent(err);
}
