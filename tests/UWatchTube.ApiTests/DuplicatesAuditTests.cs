using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>Library-wide duplicates audit: cross-channel pairs, thresholds, filters.</summary>
public sealed class DuplicatesAuditTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public DuplicatesAuditTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    private static Caption MakeCaption(Guid videoId, string text)
    {
        var normalized = TranscriptNormalizer.Normalize(text);
        var words = TranscriptNormalizer.Tokenize(normalized);
        return new Caption
        {
            VideoId = videoId, Language = "en", RawText = text,
            NormalizedText = normalized,
            MinHashSignature = MinHash.Encode(MinHash.Signature(words)),
            WordCount = words.Count,
        };
    }

    [Fact]
    public async Task Audit_Finds_Cross_Channel_Identical_Content()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var m1 = "UCDM" + tag + Guid.NewGuid().ToString("N")[..14];
        var m2 = "UCDN" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch1 = new Channel { YouTubeChannelId = m1, Name = "DM1" + tag, StorageKey = m1 };
        var ch2 = new Channel { YouTubeChannelId = m2, Name = "DM2" + tag, StorageKey = m2 };
        db.Channels.AddRange(ch1, ch2);
        await db.SaveChangesAsync();
        var v1 = new Video { YouTubeVideoId = "dm1" + tag, ChannelId = ch1.Id, Title = "Original " + tag, DurationSeconds = 3600 };
        var v2 = new Video { YouTubeVideoId = "dm2" + tag, ChannelId = ch2.Id, Title = "Reupload " + tag, DurationSeconds = 3610 };
        var v3 = new Video { YouTubeVideoId = "dm3" + tag, ChannelId = ch1.Id, Title = "Different " + tag, DurationSeconds = 600 };
        db.Videos.AddRange(v1, v2, v3);
        await db.SaveChangesAsync();
        var sameSpeech = string.Join(" ", Enumerable.Repeat("the quick brown fox jumps over the lazy dog near the river bank", 40));
        db.Captions.Add(MakeCaption(v1.Id, sameSpeech));
        db.Captions.Add(MakeCaption(v2.Id, sameSpeech + " extra outro words here"));
        db.Captions.Add(MakeCaption(v3.Id, string.Join(" ", Enumerable.Repeat("completely unrelated cooking instructions about pasta sauce", 40))));
        await db.SaveChangesAsync();

        // Cross-channel only: the identical pair, different channels.
        var cross = await client.GetFromJsonAsync<JsonDocument>(
            "/api/v1/diagnostics/duplicates?crossChannelOnly=true");
        Assert.NotNull(cross);
        var pairs = cross.RootElement.GetProperty("pairs").EnumerateArray().ToList();
        var hit = pairs.FirstOrDefault(p =>
            (p.GetProperty("a").GetProperty("videoId").GetGuid() == v1.Id &&
             p.GetProperty("b").GetProperty("videoId").GetGuid() == v2.Id) ||
            (p.GetProperty("a").GetProperty("videoId").GetGuid() == v2.Id &&
             p.GetProperty("b").GetProperty("videoId").GetGuid() == v1.Id));
        Assert.True(hit.ValueKind != JsonValueKind.Undefined, "identical cross-channel pair not found");
        Assert.True(hit.GetProperty("score").GetDouble() >= 0.9);
        Assert.False(hit.GetProperty("sameChannel").GetBoolean());
        Assert.True(cross.RootElement.GetProperty("scannedVideos").GetInt32() >= 3);

        // Strict threshold still keeps the near-identical pair.
        var strict = await client.GetFromJsonAsync<JsonDocument>(
            $"/api/v1/diagnostics/duplicates?minScore=0.9&crossChannelOnly=true");
        // Pair sides are (a,b) in scan order, not (original,reupload) — accept either.
        Assert.Contains(strict!.RootElement.GetProperty("pairs").EnumerateArray(),
            p => p.GetProperty("a").GetProperty("videoId").GetGuid() == v1.Id
                || p.GetProperty("b").GetProperty("videoId").GetGuid() == v1.Id);
    }

    [Fact]
    public async Task Audit_Finds_Same_Content_In_Another_Language()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var m1 = "UCML" + tag + Guid.NewGuid().ToString("N")[..14];
        var m2 = "UCMM" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch1 = new Channel { YouTubeChannelId = m1, Name = "ML1" + tag, StorageKey = m1 };
        var ch2 = new Channel { YouTubeChannelId = m2, Name = "ML2" + tag, StorageKey = m2 };
        db.Channels.AddRange(ch1, ch2);
        await db.SaveChangesAsync();
        var v1 = new Video { YouTubeVideoId = "ml1" + tag, ChannelId = ch1.Id, Title = "ML One " + tag, DurationSeconds = 1800 };
        var v2 = new Video { YouTubeVideoId = "ml2" + tag, ChannelId = ch2.Id, Title = "ML Two " + tag, DurationSeconds = 1810 };
        db.Videos.AddRange(v1, v2);
        await db.SaveChangesAsync();
        var malay = string.Join(" ", Enumerable.Repeat("kereta cepat berwarna merah melintasi jambatan panjang setiap pagi", 40));
        var norm = TranscriptNormalizer.Normalize(malay);
        var words = TranscriptNormalizer.Tokenize(norm);
        var sig = MinHash.Encode(MinHash.Signature(words));
        db.Captions.Add(new Caption { VideoId = v1.Id, Language = "ms", NormalizedText = norm, MinHashSignature = sig, WordCount = words.Count });
        db.Captions.Add(new Caption { VideoId = v2.Id, Language = "ms", NormalizedText = norm, MinHashSignature = sig, WordCount = words.Count });
        await db.SaveChangesAsync();

        var res = await client.GetFromJsonAsync<JsonDocument>("/api/v1/diagnostics/duplicates?crossChannelOnly=true");
        var hit = res!.RootElement.GetProperty("pairs").EnumerateArray().FirstOrDefault(p =>
            (p.GetProperty("a").GetProperty("videoId").GetGuid() == v1.Id &&
             p.GetProperty("b").GetProperty("videoId").GetGuid() == v2.Id) ||
            (p.GetProperty("a").GetProperty("videoId").GetGuid() == v2.Id &&
             p.GetProperty("b").GetProperty("videoId").GetGuid() == v1.Id));
        Assert.True(hit.ValueKind != JsonValueKind.Undefined, "identical Malay pair not found");
        Assert.Equal(1.0, hit.GetProperty("score").GetDouble(), precision: 3);
    }

    [Fact]
    public async Task Backfill_Queues_Only_Eligible_Captionless_Videos()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var m = "UCBF" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = m, Name = "BF" + tag, StorageKey = m };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var eligible = new Video { YouTubeVideoId = "bf1" + tag, ChannelId = ch.Id, Title = "BF One " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded" };
        var partial = new Video { YouTubeVideoId = "bf2" + tag, ChannelId = ch.Id, Title = "BF Two " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", IsPartialCapture = true };
        var hasCaps = new Video { YouTubeVideoId = "bf3" + tag, ChannelId = ch.Id, Title = "BF Three " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded" };
        var recent = new Video { YouTubeVideoId = "bf4" + tag, ChannelId = ch.Id, Title = "BF Four " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", LastCaptionAttemptAtUtc = DateTimeOffset.UtcNow };
        db.Videos.AddRange(eligible, partial, hasCaps, recent);
        await db.SaveChangesAsync();
        db.Captions.Add(new Caption { VideoId = hasCaps.Id, Language = "en", NormalizedText = "x", WordCount = 1 });
        await db.SaveChangesAsync();

        var res = await client.PostAsync("/api/v1/diagnostics/captions/backfill?max=50", null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(1, body!.RootElement.GetProperty("queued").GetInt32());
        // Second call finds nothing new (active job dedupe).
        var res2 = await client.PostAsync("/api/v1/diagnostics/captions/backfill?max=50", null);
        var body2 = await res2.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(0, body2!.RootElement.GetProperty("queued").GetInt32());
    }
}
