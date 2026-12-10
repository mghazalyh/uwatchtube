using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Block stubs (replies stay visible), @-mention nesting, hide/unhide,
/// friends and author activity.
/// </summary>
public sealed class ForumThreadTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public ForumThreadTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    private async Task<(Channel ch, Video v)> SeedAsync(UWatchTubeDbContext db, string tag)
    {
        var marker = "UCFT" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "FT" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video
        {
            YouTubeVideoId = "ft" + tag, ChannelId = ch.Id, Title = "Forum Vid " + tag,
            DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", ProcessingState = "Ready",
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "p-" + tag, Author = "@Spammer", Text = "buy now", LikeCount = 0, PublishedAtUtc = t0, AuthorChannelId = "UCSPAM" + tag });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "r1-" + tag, ParentYouTubeCommentId = "p-" + tag, Author = "Alice", Text = "first reply", LikeCount = 3, PublishedAtUtc = t0.AddHours(1) });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "r2-" + tag, ParentYouTubeCommentId = "p-" + tag, Author = "Bob", Text = "@Alice I agree with you", LikeCount = 1, PublishedAtUtc = t0.AddHours(2) });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "r3-" + tag, ParentYouTubeCommentId = "p-" + tag, Author = "Cara", Text = "third", LikeCount = 0, PublishedAtUtc = t0.AddHours(3) });
        await db.SaveChangesAsync();
        return (ch, v);
    }

    [Fact]
    public async Task Blocked_Parent_Becomes_Stub_With_Visible_Replies()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await SeedAsync(db, "ST" + tag);
        var block = await client.PostAsJsonAsync("/api/v1/comments/blocked-authors",
            new { authorChannelId = "UCSPAMST" + tag, authorName = "@Spammer" });
        block.EnsureSuccessStatusCode();
        try
        {
            // Player endpoint: flat + chronological, blocked parent is a stub.
            var list = await client.GetAsync($"/api/v1/videos/{(await db.Videos.AsNoTracking().FirstAsync(v => v.YouTubeVideoId == "ftST" + tag)).Id}/comments");
            list.EnsureSuccessStatusCode();
            var doc = await list.Content.ReadFromJsonAsync<JsonDocument>();
            var threads = doc!.RootElement.EnumerateArray().ToList();
            Assert.Single(threads);
            Assert.True(threads[0].GetProperty("isHidden").GetBoolean());
            Assert.Equal("", threads[0].GetProperty("text").GetString());
            var replies = threads[0].GetProperty("replies").EnumerateArray().ToList();
            Assert.Equal(3, replies.Count);
            Assert.Equal(["Alice", "Bob", "Cara"], replies.Select(r => r.GetProperty("author").GetString()).ToList());

            // Forum thread endpoint: @-mention nests Bob under Alice.
            var feed = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=ST{tag}&pageSize=10&hideRead=false&showHidden=true");
            var stub = feed!.RootElement.GetProperty("items").EnumerateArray().First();
            var detail = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments/{stub.GetProperty("id").GetGuid()}");
            var tops = detail!.RootElement.GetProperty("replies").EnumerateArray().ToList();
            Assert.Equal(2, tops.Count);
            var alice = tops.Single(r => r.GetProperty("author").GetString() == "Alice");
            var nested = alice.GetProperty("replies").EnumerateArray().ToList();
            Assert.Single(nested);
            Assert.Equal("Bob", nested[0].GetProperty("author").GetString());
        }
        finally
        {
            var rows = await client.GetFromJsonAsync<JsonDocument>("/api/v1/comments/blocked-authors");
            foreach (var row in rows!.RootElement.EnumerateArray().Where(r => r.GetProperty("authorName").GetString() == "@Spammer"))
                await client.DeleteAsync($"/api/v1/comments/blocked-authors/{row.GetProperty("id").GetGuid()}");
        }
    }

    [Fact]
    public async Task Hide_Unhide_Roundtrip_With_ShowHidden()    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await SeedAsync(db, "HD" + tag);
        var feed = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=HD{tag}&pageSize=10");
        var id = feed!.RootElement.GetProperty("items").EnumerateArray().First().GetProperty("id").GetGuid();

        var hide = await client.PostAsync($"/api/v1/comments/{id}/hide", null);
        Assert.Equal(HttpStatusCode.OK, hide.StatusCode);
        var gone = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=HD{tag}&pageSize=10");
        Assert.Equal(0, gone!.RootElement.GetProperty("total").GetInt64());
        Assert.Equal(1, gone.RootElement.GetProperty("hiddenHidden").GetInt32());
        var shown = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=HD{tag}&pageSize=10&showHidden=true");
        Assert.Equal(1, shown!.RootElement.GetProperty("total").GetInt64());
        Assert.True(shown.RootElement.GetProperty("items").EnumerateArray().First().GetProperty("isHidden").GetBoolean());

        var unhide = await client.PostAsync($"/api/v1/comments/{id}/unhide", null);
        Assert.Equal(HttpStatusCode.OK, unhide.StatusCode);
        var back = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=HD{tag}&pageSize=10");
        Assert.Equal(1, back!.RootElement.GetProperty("total").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/comments/{Guid.NewGuid()}/hide", null)).StatusCode);
    }

    [Fact]
    public async Task Friends_Add_List_Activity_Red_Flow()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await SeedAsync(db, "FR" + tag);

        var add = await client.PostAsJsonAsync("/api/v1/comments/friends", new { authorName = "alice" });
        add.EnsureSuccessStatusCode();
        try
        {
            var list = await client.GetFromJsonAsync<JsonDocument>("/api/v1/comments/friends");
            Assert.Contains(list!.RootElement.EnumerateArray(),
                r => r.GetProperty("authorName").GetString() == "alice");

            // Case-insensitive lookup finds Alice's thread + reply activity.
            var act = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments/by-author?author=ALICE&pageSize=10");
            Assert.True(act!.RootElement.GetProperty("isFriend").GetBoolean());
            Assert.True(act.RootElement.GetProperty("total").GetInt64() >= 1);
            Assert.Contains(act.RootElement.GetProperty("items").EnumerateArray(),
                i => i.GetProperty("videoTitle").GetString()!.Contains("Forum Vid FR" + tag));

            var missing = await client.GetAsync("/api/v1/comments/by-author");
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        }
        finally
        {
            var list = await client.GetFromJsonAsync<JsonDocument>("/api/v1/comments/friends");
            foreach (var row in list!.RootElement.EnumerateArray().Where(r => r.GetProperty("authorName").GetString() == "alice"))
                Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/comments/friends/{row.GetProperty("id").GetGuid()}")).StatusCode);
        }
    }
}
