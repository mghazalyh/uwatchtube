using UWatchTube.Domain;

namespace UWatchTube.Application;

/// <summary>Pure scan planning: given known IDs and fetched playlist items, decide inserts.</summary>
public static class ScanPlanner
{
    public sealed record ScanPlan(IReadOnlyList<PlaylistVideo> NewVideos, bool AllWereNew, DateTimeOffset? LatestPublished);

    public static ScanPlan Plan(IReadOnlyList<PlaylistVideo> fetched, ISet<string> knownIds)
    {
        ArgumentNullException.ThrowIfNull(fetched);
        ArgumentNullException.ThrowIfNull(knownIds);
        var fresh = fetched.Where(v => !knownIds.Contains(v.YouTubeVideoId)).ToList();
        bool allNew = fetched.Count > 0 && fresh.Count == fetched.Count;
        DateTimeOffset? latest = null;
        foreach (var v in fetched)
        {
            if (v.PublishedAtUtc is not null && (latest is null || v.PublishedAtUtc > latest))
                latest = v.PublishedAtUtc;
        }
        return new ScanPlan(fresh, allNew, latest);
    }
}

/// <summary>Duplicate decision helper (pure, testable).</summary>
public static class DuplicateDecider
{
    public sealed record Decision(DuplicateState State, bool IsDuplicate, double? Score, Guid? MatchId);

    public static Decision DecideExact(string? newHash, IReadOnlyList<(Guid id, string? hash)> candidates)
    {
        if (!string.IsNullOrWhiteSpace(newHash))
        {
            foreach (var (id, hash) in candidates)
            {
                if (!string.IsNullOrWhiteSpace(hash) && string.Equals(hash, newHash, StringComparison.OrdinalIgnoreCase))
                    return new Decision(DuplicateState.Duplicate, true, 1.0, id);
            }
        }
        return new Decision(DuplicateState.Unknown, false, null, null);
    }

    public static Decision DecideNear(double bestScore, Guid? bestId, double dupThreshold, double possibleThreshold)
    {
        var state = DuplicateClassification.Classify(bestScore, dupThreshold, possibleThreshold);
        return state switch
        {
            DuplicateState.Duplicate => new Decision(DuplicateState.Duplicate, true, bestScore, bestId),
            DuplicateState.PossibleDuplicate => new Decision(DuplicateState.PossibleDuplicate, false, bestScore, bestId),
            _ => new Decision(DuplicateState.Unique, false, bestScore, bestId),
        };
    }
}
