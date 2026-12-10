namespace UWatchTube.Infrastructure.Reco;

public sealed record RecoFeedItem(
    string YouTubeVideoId,
    string Title,
    string? ChannelTitle,
    string? ChannelId,
    string ThumbnailUrl,
    DateTimeOffset? PublishedAtUtc,
    long? DurationSeconds,
    long? ViewCount,
    bool InLibrary,
    string LibraryState,   // absent|queued|downloading|processing|ready|failed
    Guid? LocalVideoId,
    Guid? JobId);

public sealed record RecoFeedResult(
    IReadOnlyList<RecoFeedItem> Items,
    DateTimeOffset GeneratedAtUtc,
    DateTimeOffset ServedAtUtc,
    bool FromCache,
    int MaxAgeDays);
