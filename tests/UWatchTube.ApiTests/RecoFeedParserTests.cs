using System.Text.Json;
using UWatchTube.Infrastructure.Reco;

namespace UWatchTube.ApiTests;

/// <summary>Homepage renderer parsing: current lockupViewModel payloads, legacy
/// renderers, dedupe, and non-video exclusions. Fixtures are synthetic
/// (sanitized shape, no real account data).</summary>
public sealed class RecoFeedParserTests
{
    private const string Fixture = """
    {
      "contents": {
        "twoColumnBrowseResultsRenderer": {
          "tabs": [ { "richGridRenderer": { "contents": [
            { "richItemRenderer": { "content": { "lockupViewModel": {
                "contentId": "AAAAAAAAAAA", "contentType": "LOCKUP_CONTENT_TYPE_VIDEO",
                "metadata": { "lockupMetadataViewModel": {
                  "title": { "content": "Newest video" },
                  "metadata": { "contentMetadataViewModel": { "metadataRows": [
                    { "metadataParts": [ { "text": { "content": "Channel One" } },
                                         { "text": { "content": "24K views" } } ] } ] } } } },
                "contentImage": { "thumbnailViewModel": { "overlays": [
                  { "thumbnailBottomOverlayViewModel": { "badges": [
                    { "thumbnailBadgeViewModel": { "text": "34:32" } } ] } } ] } } } } } },
            { "richItemRenderer": { "content": { "lockupViewModel": {
                "contentId": "AAAAAAAAAAA", "contentType": "LOCKUP_CONTENT_TYPE_VIDEO",
                "metadata": { "lockupMetadataViewModel": { "title": { "content": "Duplicate id" } } } } } } },
            { "richItemRenderer": { "content": { "lockupViewModel": {
                "contentId": "PLplaylist01", "contentType": "LOCKUP_CONTENT_TYPE_PLAYLIST",
                "metadata": { "lockupMetadataViewModel": { "title": { "content": "A playlist" } } } } } } },
            { "richItemRenderer": { "content": { "videoRenderer": {
                "videoId": "BBBBBBBBBBB",
                "title": { "runs": [ { "text": "Legacy renderer video" } ] },
                "ownerText": { "runs": [ { "text": "Channel Two" } ] },
                "lengthText": { "simpleText": "12:01" },
                "viewCountText": { "simpleText": "1,000 views" } } } } },
            { "richItemRenderer": { "content": { "adSlotRenderer": { "adSlotMetadata": { } } } } },
            { "richItemRenderer": { "content": { "lockupViewModel": {
                "contentId": "nope", "contentType": "LOCKUP_CONTENT_TYPE_VIDEO" } } } }
          ] } } ]
        }
      }
    }
    """;

    [Fact]
    public void Parse_ExtractsLockupAndLegacy_DedupesAndSkipsNonVideos()
    {
        using var doc = JsonDocument.Parse(Fixture);
        var items = RecoFeedParser.Parse(doc);
        Assert.Equal(2, items.Count);
        Assert.Equal("AAAAAAAAAAA", items[0].YouTubeVideoId);
        Assert.Equal("Newest video", items[0].Title);
        Assert.Equal("Channel One", items[0].ChannelTitle);
        Assert.Equal("34:32", items[0].DurationText);
        Assert.Equal("24K views", items[0].ViewText);
        Assert.Equal("BBBBBBBBBBB", items[1].YouTubeVideoId);
        Assert.Equal("Legacy renderer video", items[1].Title);
    }

    [Fact]
    public void Parse_EmptyPayload_ReturnsEmpty()
    {
        using var doc = JsonDocument.Parse("""{"contents":{}}""");
        Assert.Empty(RecoFeedParser.Parse(doc));
    }

    [Fact]
    public void Parse_IgnoresPlaylistAndInvalidIds()
    {
        using var doc = JsonDocument.Parse(Fixture);
        var ids = RecoFeedParser.Parse(doc).Select(i => i.YouTubeVideoId).ToList();
        Assert.DoesNotContain("PLplaylist01", ids);
        Assert.DoesNotContain("nope", ids);
    }

    [Fact]
    public void FindContinuationToken_ReturnsFirstToken()
    {
        using var doc = JsonDocument.Parse("""
        { "contents": { "grid": [
          { "item": { "continuationItemRenderer": {
              "continuationEndpoint": { "continuationCommand": { "token": "TOKEN_A" } } } } }
        ] } }
        """);
        Assert.Equal("TOKEN_A", RecoFeedParser.FindContinuationToken(doc.RootElement));
    }

    [Fact]
    public void FindContinuationToken_None_ReturnsNull()
    {
        using var doc = JsonDocument.Parse("""{"contents":{}}""");
        Assert.Null(RecoFeedParser.FindContinuationToken(doc.RootElement));
    }

    [Fact]
    public void Parse_MalformedJson_Throws()
    {
        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse("""{"contents": [ """));
    }
}
