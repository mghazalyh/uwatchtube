using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>Ranks tiers, unblock-by-author, ranker unit rules.</summary>
public sealed class ForumRanksTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public ForumRanksTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    [Fact]
    public async Task Ranks_Assign_Top_Tiers_And_Unblock_By_Author_Works()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCRK" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "RK" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video
        {
            YouTubeVideoId = "rk" + tag, ChannelId = ch.Id, Title = "Rank Vid " + tag,
            DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", ProcessingState = "Ready",
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        // 100 authors: whale (50) + 99 singles. Whale = rank 1/100 = top1.
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 50; i++)
            db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = $"w{i}-{tag}", Author = "@Whale", Text = "w", LikeCount = 0, PublishedAtUtc = t0 });
        for (int i = 0; i < 99; i++)
            db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = $"s{i}-{tag}", Author = $"@Single{i}", Text = "s", LikeCount = 0, PublishedAtUtc = t0 });
        await db.SaveChangesAsync();

        var resp = await client.GetAsync($"/api/v1/comments/ranks?channelId={ch.Id}");
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        var rows = doc!.RootElement.EnumerateArray().ToList();
        var whale = rows.First(r => r.GetProperty("author").GetString() == "@Whale");
        Assert.Equal("top1", whale.GetProperty("tier").GetString());
        Assert.Equal(50, whale.GetProperty("comments").GetInt32());
        // Singles have 1 comment (< 5 minimum): no tier (omitted as null).
        Assert.All(rows.Where(r => r.GetProperty("author").GetString()!.StartsWith("@Single")),
            r => Assert.False(r.TryGetProperty("tier", out var t) && t.ValueKind == JsonValueKind.String));

        var missing = await client.GetAsync("/api/v1/comments/ranks");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        // Unblock-by-author removes the row without its id.
        var block = await client.PostAsJsonAsync("/api/v1/comments/blocked-authors", new { authorName = "@Whale" });
        block.EnsureSuccessStatusCode();
        try
        {
            var un = await client.DeleteAsync("/api/v1/comments/blocked-authors/by-author?authorName=%40Whale");
            Assert.Equal(HttpStatusCode.OK, un.StatusCode);
            var unDoc = await un.Content.ReadFromJsonAsync<JsonDocument>();
            Assert.Equal(1, unDoc!.RootElement.GetProperty("removed").GetInt32());
            var gone = await client.DeleteAsync("/api/v1/comments/blocked-authors/by-author?authorName=%40Whale");
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        }
        finally
        {
            var list = await client.GetFromJsonAsync<JsonDocument>("/api/v1/comments/blocked-authors");
            foreach (var row in list!.RootElement.EnumerateArray().Where(r => r.GetProperty("authorName").GetString() == "@Whale"))
                await client.DeleteAsync($"/api/v1/comments/blocked-authors/{row.GetProperty("id").GetGuid()}");
        }
    }

    [Fact]
    public async Task Videos_Endpoint_Groups_And_Mark_Video_Read_Works()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCVX" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "VX" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v1 = new Video { YouTubeVideoId = "vx1" + tag, ChannelId = ch.Id, Title = "VX One " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", ProcessingState = "Ready" };
        var v2 = new Video { YouTubeVideoId = "vx2" + tag, ChannelId = ch.Id, Title = "VX Two " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", ProcessingState = "Ready" };
        db.Videos.AddRange(v1, v2);
        await db.SaveChangesAsync();
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        db.VideoComments.Add(new VideoComment { VideoId = v1.Id, YouTubeCommentId = "x1-" + tag, Author = "A", Text = "one", LikeCount = 5, PublishedAtUtc = t0 });
        db.VideoComments.Add(new VideoComment { VideoId = v1.Id, YouTubeCommentId = "x2-" + tag, Author = "B", Text = "two", LikeCount = 1, PublishedAtUtc = t0.AddHours(1) });
        db.VideoComments.Add(new VideoComment { VideoId = v1.Id, YouTubeCommentId = "x2r-" + tag, ParentYouTubeCommentId = "x2-" + tag, Author = "C", Text = "reply", LikeCount = 0, PublishedAtUtc = t0.AddHours(2) });
        db.VideoComments.Add(new VideoComment { VideoId = v2.Id, YouTubeCommentId = "y1-" + tag, Author = "D", Text = "other", LikeCount = 0, PublishedAtUtc = t0 });
        await db.SaveChangesAsync();
        // v1 watched, v2 unwatched.
        db.PlaybackProgress.Add(new PlaybackProgress { VideoId = v1.Id, IsCompleted = true, Percentage = 100, CompletedAtUtc = t0 });
        await db.SaveChangesAsync();

        var feed = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments/videos?search={tag}&pageSize=10&sort=threads");
        Assert.Equal(2, feed!.RootElement.GetProperty("total").GetInt64());
        var first = feed.RootElement.GetProperty("items").EnumerateArray().First();
        Assert.Equal("VX One " + tag, first.GetProperty("videoTitle").GetString());
        Assert.Equal(2, first.GetProperty("threadCount").GetInt32());
        Assert.Equal(1, first.GetProperty("replyCount").GetInt32());
        Assert.Equal(2, first.GetProperty("unreadCount").GetInt32());
        Assert.True(first.GetProperty("isWatched").GetBoolean());
        Assert.False(feed.RootElement.GetProperty("items").EnumerateArray().Last().GetProperty("isWatched").GetBoolean());

        var mark = await client.PostAsync($"/api/v1/comments/videos/{v1.Id}/read", null);
        Assert.Equal(HttpStatusCode.OK, mark.StatusCode);
        var after = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments/videos?search={tag}&pageSize=10");
        // v1 fully read -> hidden by default hideRead.
        Assert.Equal(1, after!.RootElement.GetProperty("total").GetInt64());
        Assert.Equal("VX Two " + tag, after.RootElement.GetProperty("items").EnumerateArray().First().GetProperty("videoTitle").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/comments/videos/{Guid.NewGuid()}/read", null)).StatusCode);
    }
}
