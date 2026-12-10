using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Thread read-state and video watched-state are fully independent systems:
/// hiding a thread never watches its video, and watching a video never hides
/// its threads.
/// </summary>
public sealed class ForumReadWatchTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public ForumReadWatchTests(CustomFactory factory) => _factory = factory;

    [Fact]
    public async Task ThreadRead_Does_Not_Watch_Video_And_Watch_Does_Not_Hide_Thread()
    {
        var client = _factory.CreateClient();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCRW" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "RW" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video
        {
            YouTubeVideoId = "rw" + tag, ChannelId = ch.Id, Title = "RW Vid " + tag,
            DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", ProcessingState = "Ready",
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        var t0 = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero);
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "rw-t-" + tag, Author = "A", Text = "thread RW" + tag, LikeCount = 3, PublishedAtUtc = t0 });
        await db.SaveChangesAsync();
        var thread = await db.VideoComments.AsNoTracking().FirstAsync(c => c.YouTubeCommentId == "rw-t-" + tag);

        // Direction 1: hiding the thread must not watch the video.
        var mark = await client.PostAsync($"/api/v1/comments/{thread.Id}/read", null);
        Assert.Equal(HttpStatusCode.OK, mark.StatusCode);
        using (var s2 = _factory.Services.CreateScope())
        {
            var db2 = s2.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.False(await db2.PlaybackProgress.AnyAsync(p => p.VideoId == v.Id));
        }
        var lib = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/videos?channelId={ch.Id}");
        Assert.Contains(lib!.RootElement.GetProperty("items").EnumerateArray(),
            e => e.GetProperty("youtubeVideoId").GetString() == v.YouTubeVideoId);

        // Direction 2: watching the video must not hide the thread.
        var un = await client.PostAsync($"/api/v1/comments/{thread.Id}/unread", null);
        Assert.Equal(HttpStatusCode.OK, un.StatusCode);
        var watch = await client.PostAsync($"/api/v1/videos/{v.Id}/mark-watched", null);
        Assert.Equal(HttpStatusCode.OK, watch.StatusCode);
        var feed = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/comments?search=rw{tag}&pageSize=10&hideRead=true");
        var items = feed!.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(items);
        Assert.False(items[0].GetProperty("isRead").GetBoolean());

        // Restore: video back to unwatched so nothing leaks into other tests.
        var restore = await client.PostAsync($"/api/v1/videos/{v.Id}/mark-unwatched", null);
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
    }
}
