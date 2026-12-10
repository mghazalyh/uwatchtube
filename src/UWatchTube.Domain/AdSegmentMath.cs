using System.Text.RegularExpressions;

namespace UWatchTube.Domain;

/// <summary>Pure ad-read detection math (no I/O): parse timestamped VTT cues,
/// find spans of words repeated across sibling videos. Unit-tested.</summary>
public static class AdSegmentMath
{
    public const int ShingleWords = 10;
    public const double MinSpanSeconds = 20;
    public const double BridgeGapSeconds = 5;
    public const double EdgePadSeconds = 2;

    private static readonly Regex TsRegex = new(
        @"(?:(\d+):)?([0-5]?\d):([0-5]?\d)[\.,](\d{1,3})",
        RegexOptions.Compiled);

    public sealed record Cue(double StartSeconds, double EndSeconds, string Text);

    /// <summary>Parse WEBVTT cue blocks into timestamped text. Tolerates
    /// cue identifiers, settings suffixes and MM:SS.mmm forms.</summary>
    public static List<Cue> ParseVttCues(string? vtt)
    {
        var cues = new List<Cue>();
        if (string.IsNullOrWhiteSpace(vtt)) return cues;
        var blocks = Regex.Split(vtt, @"\r?\n\s*\r?\n");
        foreach (var block in blocks)
        {
            var lines = block.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var arrow = lines.FindIndex(l => l.Contains("-->"));
            if (arrow < 0) continue;
            var parts = lines[arrow].Split(new[] { "-->" }, StringSplitOptions.None);
            if (parts.Length != 2) continue;
            if (!TryParseTs(parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var start))
                continue;
            if (!TryParseTs(parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var end))
                continue;
            if (end <= start) continue;
            var text = string.Join(" ", lines.Skip(arrow + 1));
            if (!string.IsNullOrWhiteSpace(text))
                cues.Add(new Cue(start, end, text));
        }
        cues.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));
        return cues;
    }

    private static bool TryParseTs(string? s, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var m = TsRegex.Match(s.Trim());
        if (!m.Success) return false;
        var h = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 0;
        var min = int.Parse(m.Groups[2].Value);
        var sec = int.Parse(m.Groups[3].Value);
        var frac = m.Groups[4].Value.PadRight(3, '0')[..3];
        seconds = h * 3600 + min * 60 + sec + int.Parse(frac) / 1000.0;
        return true;
    }

    /// <summary>Tokenize cues into a timed word stream (each word stamped
    /// with its cue start; normalization matches the caption pipeline).</summary>
    public static List<(string Word, double Seconds)> TimedWords(IReadOnlyList<Cue> cues)
    {
        var words = new List<(string, double)>();
        foreach (var cue in cues)
        {
            foreach (var w in TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(cue.Text)))
                words.Add((w, cue.StartSeconds));
        }
        return words;
    }

    /// <summary>Shingle-hash a word stream for history indexing.</summary>
    public static HashSet<string> ShingleSet(IReadOnlyList<string> words, int shingleSize = ShingleWords)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (words.Count < shingleSize) return set;
        var shingles = MinHash.Shingles(words, shingleSize);
        foreach (var s in shingles) set.Add(s);
        return set;
    }

    public sealed record RepeatSpan(double StartSeconds, double EndSeconds, double Density);

    /// <summary>Find spans where shingles also appear in sibling videos.
    /// Coverage is computed over the whole word stream (matching history
    /// construction exactly — per-cue windows would miss short cues), then
    /// mapped back to cues. Consecutive covered cues bridge gaps up to
    /// maxGapSec (transcription variance splits runs); spans shorter than
    /// minSpanSec are dropped (kills greetings/catchphrases); edges padded
    /// for timestamp drift.</summary>
    public static List<RepeatSpan> FindRepeatSpans(
        IReadOnlyList<Cue> cues,
        ISet<string> history,
        int shingleSize = ShingleWords,
        double maxGapSec = BridgeGapSeconds,
        double minSpanSec = MinSpanSeconds,
        double padSec = EdgePadSeconds)
    {
        var spans = new List<RepeatSpan>();
        if (cues.Count == 0 || history.Count == 0) return spans;
        // Whole-stream words with cue ownership.
        var words = new List<string>();
        var owner = new List<int>();
        for (int ci = 0; ci < cues.Count; ci++)
        {
            foreach (var w in TranscriptNormalizer.Tokenize(TranscriptNormalizer.Normalize(cues[ci].Text)))
            {
                words.Add(w);
                owner.Add(ci);
            }
        }
        var coveredWord = new bool[words.Count];
        for (int i = 0; i + shingleSize <= words.Count; i++)
        {
            var shingle = string.Join(" ", words.Skip(i).Take(shingleSize));
            if (history.Contains(shingle))
                for (int k = i; k < i + shingleSize; k++) coveredWord[k] = true;
        }
        var covered = new bool[cues.Count];
        for (int i = 0; i < words.Count; i++)
            if (coveredWord[i]) covered[owner[i]] = true;
        // Group covered cues, bridging small time gaps.
        int? runStart = null;
        int runCovered = 0, runTotal = 0;
        void Flush(int endExclusive)
        {
            if (!runStart.HasValue) return;
            var s = runStart.Value;
            var e = endExclusive - 1;
            var start = Math.Max(0, cues[s].StartSeconds - padSec);
            var end = cues[e].EndSeconds + padSec;
            if (end - start >= minSpanSec)
                spans.Add(new RepeatSpan(start, end, (double)runCovered / Math.Max(1, runTotal)));
            runStart = null;
            runCovered = 0;
            runTotal = 0;
        }
        for (int i = 0; i < cues.Count; i++)
        {
            if (!covered[i])
            {
                // Peek: gap bridged only if a covered cue resumes soon.
                int j = i;
                while (j < cues.Count && !covered[j] &&
                       cues[j].StartSeconds - cues[i].StartSeconds <= maxGapSec) j++;
                if (runStart.HasValue && j < cues.Count && covered[j])
                {
                    // Absorb the gap into the run (counted, not covered).
                    runTotal += j - i;
                    i = j - 1;
                    continue;
                }
                Flush(i);
                continue;
            }
            runStart ??= i;
            runCovered++;
            runTotal++;
            if (i + 1 < cues.Count && cues[i + 1].StartSeconds - cues[i].EndSeconds > maxGapSec)
                Flush(i + 1);
        }
        Flush(cues.Count);
        return spans;
    }
}
