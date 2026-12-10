using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Forum feed: cross-video threads, sorting, read-state, block filtering.
/// </summary>
public sealed class ForumTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public ForumTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    private async Task<(Channel ch, Video v1, Video v2)> SeedAsync(UWatchTubeDbContext db, string tag)
    {
        var marker = "UCFM" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "FM" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        var v1 = new Video { YouTubeVideoId = "fm1" + tag, ChannelId = ch.Id, Title = "Vid One " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", ProcessingState = "Ready" };
        var v2 = new Video { YouTubeVideoId = "fm2" + tag, ChannelId = ch.Id, Title = "Vid Two " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", ProcessingState = "Ready" };
        db.Videos.AddRange(v1, v2);
        await db.SaveChangesAsync();
        // v1: hot thread (50 likes, 2 replies) + quiet thread.
        db.VideoComments.Add(new VideoComment { VideoId = v1.Id, YouTubeCommentId = "t-hot-" + tag, Author = "Hot", Text = "hot take", LikeCount = 50, PublishedAtUtc = t0 });
        db.VideoComments.Add(new VideoComment { VideoId = v1.Id, YouTubeCommentId = "t-hot-r1-" + tag, ParentYouTubeCommentId = "t-hot-" + tag, Author = "R1", Text = "agree", LikeCount = 1, PublishedAtUtc = t0.AddHours(1) });
        db.VideoComments.Add(new VideoComment { VideoId = v1.Id, YouTubeCommentId = "t-hot-r2-" + tag, ParentYouTubeCommentId = "t-hot-" + tag, Author = "R2", Text = "disagree", LikeCount = 2, PublishedAtUtc = t0.AddHours(2) });
        db.VideoComments.Add(new VideoComment { VideoId = v1.Id, YouTubeCommentId = "t-quiet-" + tag, Author = "Quiet", Text = "hello", LikeCount = 1, PublishedAtUtc = t0.AddHours(5) });
        // v2: newer thread, medium likes.
        db.VideoComments.Add(new VideoComment { VideoId = v2.Id, YouTubeCommentId = "t-new-" + tag, Author = "New", Text = "fresh", LikeCount = 5, PublishedAtUtc = t0.AddHours(10) });
        await db.SaveChangesAsync();
        return (ch, v1, v2);
    }

    [Fact]
    public async Task Feed_Sorts_Filters_And_Counts()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var (ch, v1, v2) = await SeedAsync(db, "S" + tag);

        // Top sort: hot thread first.
        var top = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?sort=top&pageSize=10&search=S{tag}");
        var items = top!.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, top.RootElement.GetProperty("total").GetInt64());
        Assert.Equal("Hot", items[0].GetProperty("author").GetString());
        Assert.Equal(2, items[0].GetProperty("replyCount").GetInt32());
        Assert.Equal("Vid One S" + tag, items[0].GetProperty("videoTitle").GetString());

        // New sort: newest thread first.
        var fresh = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?sort=new&pageSize=10&search=S{tag}");
        Assert.Equal("New", fresh!.RootElement.GetProperty("items").EnumerateArray().First().GetProperty("author").GetString());

        // Replies sort: hot (2 replies) first.
        var reps = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?sort=replies&pageSize=10&search=S{tag}");
        Assert.Equal("Hot", reps!.RootElement.GetProperty("items").EnumerateArray().First().GetProperty("author").GetString());

        // Video filter.
        var vf = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?videoId={v2.Id}&pageSize=10");
        Assert.Equal(1, vf!.RootElement.GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task Read_Hides_With_HideRead_And_Unread_Restores()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await SeedAsync(db, "R" + tag);
        var all = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=R{tag}&pageSize=10&hideRead=false");
        var first = all!.RootElement.GetProperty("items").EnumerateArray().First();
        var id = first.GetProperty("id").GetGuid();
        Assert.False(first.GetProperty("isRead").GetBoolean());

        var mark = await client.PostAsync($"/api/v1/comments/{id}/read", null);
        Assert.Equal(HttpStatusCode.OK, mark.StatusCode);

        var hidden = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=R{tag}&pageSize=10&hideRead=true");
        Assert.Equal(2, hidden!.RootElement.GetProperty("total").GetInt64());
        Assert.Equal(1, hidden.RootElement.GetProperty("readHidden").GetInt32());
        // Disabled filter still shows it, flagged read.
        var shown = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=R{tag}&pageSize=10&hideRead=false");
        Assert.Equal(3, shown!.RootElement.GetProperty("total").GetInt64());

        var un = await client.PostAsync($"/api/v1/comments/{id}/unread", null);
        Assert.Equal(HttpStatusCode.OK, un.StatusCode);
        var back = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=R{tag}&pageSize=10&hideRead=true");
        Assert.Equal(3, back!.RootElement.GetProperty("total").GetInt64());

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/comments/{Guid.NewGuid()}/read", null)).StatusCode);
    }

    [Fact]
    public async Task Video_Filter_Returns_Total_Comment_Count()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var (_, v1, _) = await SeedAsync(db, "T" + tag);
        // v1 has 2 threads + 2 replies = 4 stored rows.
        var feed = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?videoId={v1.Id}&pageSize=10&hideRead=false");
        Assert.Equal(2, feed!.RootElement.GetProperty("total").GetInt64());
        Assert.Equal(4, feed.RootElement.GetProperty("videoTotalComments").GetInt64());
        // Read-state filtering shrinks `total` but the all-rows count is unaffected.
        var hotId = feed.RootElement.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("author").GetString() == "Hot").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/comments/{hotId}/read", null)).StatusCode);
        var hidden = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?videoId={v1.Id}&pageSize=10&hideRead=true");
        Assert.Equal(1, hidden!.RootElement.GetProperty("total").GetInt64());
        Assert.Equal(4, hidden.RootElement.GetProperty("videoTotalComments").GetInt64());
        // Unscoped feed carries no video count (nulls are omitted from JSON).
        var all = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=T{tag}&pageSize=10");
        Assert.False(all!.RootElement.TryGetProperty("videoTotalComments", out _));
    }

    [Fact]
    public async Task Blocked_Authors_Excluded_With_Count()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await SeedAsync(db, "B" + tag);
        var block = await client.PostAsJsonAsync("/api/v1/comments/blocked-authors", new { authorName = "Hot" });
        block.EnsureSuccessStatusCode();
        try
        {
            // Blocked parent survives as a redacted stub so its visible
            // replies stay readable; the stub itself counts as hidden.
            var feed = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=B{tag}&pageSize=10");
            Assert.Equal(3, feed!.RootElement.GetProperty("total").GetInt64());
            Assert.Equal(1, feed.RootElement.GetProperty("blockedHidden").GetInt32());
            var stub = feed.RootElement.GetProperty("items").EnumerateArray()
                .Single(t => t.GetProperty("author").GetString() == "Hot");
            Assert.True(stub.GetProperty("isHidden").GetBoolean());
            Assert.Equal("", stub.GetProperty("text").GetString());
        }
        finally
        {
            var list = await client.GetFromJsonAsync<JsonDocument>("/api/v1/comments/blocked-authors");
            foreach (var row in list!.RootElement.EnumerateArray().Where(r => r.GetProperty("authorName").GetString() == "Hot"))
                await client.DeleteAsync($"/api/v1/comments/blocked-authors/{row.GetProperty("id").GetGuid()}");
        }
    }

    [Fact]
    public async Task Thread_Returns_Replies_Chronologically()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await SeedAsync(db, "T" + tag);
        var feed = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=T{tag}&pageSize=10");
        var hot = feed!.RootElement.GetProperty("items").EnumerateArray().First(t => t.GetProperty("author").GetString() == "Hot");
        var detail = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments/{hot.GetProperty("id").GetGuid()}");
        var replies = detail!.RootElement.GetProperty("replies").EnumerateArray().ToList();
        Assert.Equal(2, replies.Count);
        Assert.Equal("R1", replies[0].GetProperty("author").GetString());
        Assert.Equal("Vid One T" + tag, detail.RootElement.GetProperty("thread").GetProperty("videoTitle").GetString());
    }
}
