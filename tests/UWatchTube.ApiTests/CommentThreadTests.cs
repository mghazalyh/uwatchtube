using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Comment threads: chronological replies, entity decoding, full refresh.
/// </summary>
public sealed class CommentThreadTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public CommentThreadTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    [Fact]
    public async Task Replies_Are_Chronological_And_Text_Is_Decoded()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCCMT" + tag + Guid.NewGuid().ToString("N")[..12];
        var ch = new Channel { YouTubeChannelId = marker, Name = "Cmt", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "cmt" + tag, ChannelId = ch.Id, Title = "Commented", CommentCount = 5 };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        // Two threads: low-likes thread first in seed order, high-likes second.
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "p1", Author = "A", Text = "first", LikeCount = 1, PublishedAtUtc = t0 });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "p2", Author = "B", Text = "second", LikeCount = 50, PublishedAtUtc = t0 });
        // Replies to p1: inserted out of order, mixed likes; one has entities.
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "r3", ParentYouTubeCommentId = "p1", Author = "C", Text = "third", LikeCount = 99, PublishedAtUtc = t0.AddHours(3) });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "r1", ParentYouTubeCommentId = "p1", Author = "D", Text = "fish &amp; chips", LikeCount = 0, PublishedAtUtc = t0.AddHours(1) });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "r2", ParentYouTubeCommentId = "p1", Author = "E", Text = "second reply", LikeCount = 2, PublishedAtUtc = t0.AddHours(2) });
        await db.SaveChangesAsync();

        var resp = await client.GetAsync($"/api/v1/videos/{v.Id}/comments");
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        var threads = doc!.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, threads.Count);
        // Top-level stays like-ordered (YouTube-style).
        Assert.Equal("B", threads[0].GetProperty("author").GetString());
        var p1 = threads.Single(t => t.GetProperty("author").GetString() == "A");
        var replies = p1.GetProperty("replies").EnumerateArray().ToList();
        Assert.Equal(3, replies.Count);
        // Replies are chronological, not like-ordered.
        Assert.Equal(["D", "E", "C"], replies.Select(r => r.GetProperty("author").GetString()).ToList());
        // Stored entities are decoded on read.
        Assert.Equal("fish & chips", replies[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Refresh_Retrieves_All_Threads_And_Replies()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCCMR" + tag + Guid.NewGuid().ToString("N")[..12];
        var ch = new Channel { YouTubeChannelId = marker, Name = "CmtR", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "cmtr" + tag, ChannelId = ch.Id, Title = "CommentedR" };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        // 60 threads (more than the old 50 cap), each with 3 replies.
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        var threads = Enumerable.Range(0, 60).Select(i =>
            new YouTubeComment($"t{i}-{tag}", $"User{i}", $"Thread {i}", i, t0.AddMinutes(i),
                Enumerable.Range(0, 3).Select(r =>
                    new YouTubeComment($"t{i}-{tag}-r{r}", $"Replier{r}", $"Reply {r}", r, t0.AddMinutes(i).AddSeconds(r + 1))).ToList(),
                3)).ToList();
        FakeYouTubeForApi.TopCommentsOverride.AddRange(threads);
        try
        {
            var refresh = await client.PostAsync($"/api/v1/videos/{v.Id}/comments/refresh", null);
            refresh.EnsureSuccessStatusCode();

            using var verify = _factory.Services.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.Equal(60, await db2.VideoComments.CountAsync(c => c.VideoId == v.Id && c.ParentYouTubeCommentId == null));
            Assert.Equal(180, await db2.VideoComments.CountAsync(c => c.VideoId == v.Id && c.ParentYouTubeCommentId != null));

            var list = await client.GetAsync($"/api/v1/videos/{v.Id}/comments");
            var doc = await list.Content.ReadFromJsonAsync<JsonDocument>();
            var got = doc!.RootElement.EnumerateArray().ToList();
            Assert.Equal(60, got.Count);
            Assert.All(got, t => Assert.Equal(3, t.GetProperty("replies").GetArrayLength()));
        }
        finally
        {
            FakeYouTubeForApi.TopCommentsOverride.Clear();
        }
    }

    [Fact]
    public async Task Block_Hides_Author_Unblock_Restores()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCCMB" + tag + Guid.NewGuid().ToString("N")[..12];
        var ch = new Channel { YouTubeChannelId = marker, Name = "CmtB", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "cmtb" + tag, ChannelId = ch.Id, Title = "CommentedB" };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "spam1", Author = "@spambot-x1", Text = "spam", LikeCount = 0, PublishedAtUtc = t0, AuthorChannelId = "UCSPAM00000000000000001" });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "spam1r", ParentYouTubeCommentId = "spam1", Author = "@spambot-x1", Text = "spam reply", LikeCount = 0, PublishedAtUtc = t0.AddMinutes(1), AuthorChannelId = "UCSPAM00000000000000001" });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "ok1", Author = "Real", Text = "hello", LikeCount = 5, PublishedAtUtc = t0, AuthorChannelId = "UCOK00000000000000000001" });
        await db.SaveChangesAsync();

        static async Task<JsonDocument> GetTree(HttpClient c, Guid id)
        {
            var r = await c.GetAsync($"/api/v1/videos/{id}/comments");
            r.EnsureSuccessStatusCode();
            return (await r.Content.ReadFromJsonAsync<JsonDocument>())!;
        }
        static async Task<int> BlockCount(HttpClient c)
        {
            var l = await c.GetFromJsonAsync<JsonDocument>("/api/v1/comments/blocked-authors");
            return l!.RootElement.GetArrayLength();
        }
        Assert.Equal(2, (await GetTree(client, v.Id)).RootElement.GetArrayLength());
        var before = await BlockCount(client);

        var block = await client.PostAsJsonAsync("/api/v1/comments/blocked-authors",
            new { authorChannelId = "UCSPAM00000000000000001", authorName = "@spambot-x1", reason = "spam", youtubeCommentId = "spam1", videoId = v.Id });
        block.EnsureSuccessStatusCode();
        var blockDoc = await block.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal("SkippedNoOAuth", blockDoc!.RootElement.GetProperty("youtubeReport").GetString());
        var blockedId = blockDoc.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(before + 1, await BlockCount(client));

        try
        {
            var after = await GetTree(client, v.Id);
            Assert.Equal(1, after.RootElement.GetArrayLength());
            Assert.Equal("Real", after.RootElement[0].GetProperty("author").GetString());
        }
        finally
        {
            var un = await client.DeleteAsync($"/api/v1/comments/blocked-authors/{blockedId}");
            Assert.Equal(HttpStatusCode.NoContent, un.StatusCode);
        }
        Assert.Equal(before, await BlockCount(client));
        Assert.Equal(2, (await GetTree(client, v.Id)).RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Block_Name_Fallback_Hides_Legacy_Rows_Without_Channel_Id()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCCMN" + tag + Guid.NewGuid().ToString("N")[..12];
        var ch = new Channel { YouTubeChannelId = marker, Name = "CmtN", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "cmtn" + tag, ChannelId = ch.Id, Title = "CommentedN" };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        // Legacy row: no channel id. Same display name, different identity (has id).
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "legacy1", Author = "@Clone", Text = "old", LikeCount = 0, PublishedAtUtc = t0, AuthorChannelId = null });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "other1", Author = "@Clone", Text = "other", LikeCount = 0, PublishedAtUtc = t0, AuthorChannelId = "UCOTHER0000000000000001" });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "fine1", Author = "Fine", Text = "fine", LikeCount = 0, PublishedAtUtc = t0, AuthorChannelId = "UCFINE000000000000000001" });
        await db.SaveChangesAsync();

        // Block by name only (no channel id): hides only the legacy row.
        var block = await client.PostAsJsonAsync("/api/v1/comments/blocked-authors", new { authorName = "@Clone" });
        block.EnsureSuccessStatusCode();
        try
        {
            var resp = await client.GetAsync($"/api/v1/videos/{v.Id}/comments");
            var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
            var texts = doc!.RootElement.EnumerateArray().Select(t => t.GetProperty("text").GetString()).ToHashSet();
            Assert.DoesNotContain("old", texts);
            // The identified @Clone row (different identity) stays visible.
            Assert.Contains("other", texts);
            Assert.Contains("fine", texts);
        }
        finally
        {
            var list = await client.GetFromJsonAsync<JsonDocument>("/api/v1/comments/blocked-authors");
            foreach (var row in list!.RootElement.EnumerateArray().Where(r => r.GetProperty("authorName").GetString() == "@Clone"))
                await client.DeleteAsync($"/api/v1/comments/blocked-authors/{row.GetProperty("id").GetGuid()}");
        }
    }

    [Fact]
    public async Task Refresh_Updates_Edited_Comments()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCCME" + tag + Guid.NewGuid().ToString("N")[..12];
        var ch = new Channel { YouTubeChannelId = marker, Name = "CmtE", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "cmte" + tag, ChannelId = ch.Id, Title = "CommentedE" };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "e1", Author = "Ann", Text = "Old text", LikeCount = 1 });
        await db.SaveChangesAsync();

        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        FakeYouTubeForApi.TopCommentsOverride.Add(new YouTubeComment("e1", "Ann", "Edited text", 42, t0));
        try
        {
            var refresh = await client.PostAsync($"/api/v1/videos/{v.Id}/comments/refresh", null);
            refresh.EnsureSuccessStatusCode();
            using var verify = _factory.Services.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var row = await db2.VideoComments.SingleAsync(c => c.VideoId == v.Id && c.YouTubeCommentId == "e1");
            Assert.Equal("Edited text", row.Text);
            Assert.Equal(42, row.LikeCount);
        }
        finally
        {
            FakeYouTubeForApi.TopCommentsOverride.Clear();
        }
    }

    [Fact]
    public async Task Refresh_With_Duplicate_Comment_In_Payload_Succeeds_Once()
    {
        // YouTube sometimes returns the same reply inline and in the
        // follow-up fetch: the refresh must stay idempotent, not 500.
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCCMD" + tag + Guid.NewGuid().ToString("N")[..12];
        var ch = new Channel { YouTubeChannelId = marker, Name = "CmtD", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "cmtd" + tag, ChannelId = ch.Id, Title = "CommentedD" };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        var dup = new YouTubeComment("dup1", "Ann", "Same twice", 5, t0,
            new List<YouTubeComment>
            {
                new("dup1r", "Bob", "reply", 1, t0.AddHours(1)),
                // Same reply id repeated (inline + follow-up overlap).
                new("dup1r", "Bob", "reply", 1, t0.AddHours(1)),
            }, 2);
        FakeYouTubeForApi.TopCommentsOverride.Add(dup);
        try
        {
            var refresh = await client.PostAsync($"/api/v1/videos/{v.Id}/comments/refresh", null);
            Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
            using var verify = _factory.Services.CreateScope();
            var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.Equal(1, await db2.VideoComments.CountAsync(c => c.VideoId == v.Id && c.YouTubeCommentId == "dup1r"));
        }
        finally
        {
            FakeYouTubeForApi.TopCommentsOverride.Clear();
        }
    }
}
