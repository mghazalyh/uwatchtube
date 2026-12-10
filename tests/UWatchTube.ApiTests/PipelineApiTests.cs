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
/// API coverage for subscriptions, DownloadLatestNow, caption ordering,
/// dashboard semantics, diagnostics truthfulness and portable paths.
/// </summary>
public sealed class PipelineApiTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public PipelineApiTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    [Fact]
    public async Task Unsubscribe_Preserves_Videos_And_Hides_Channel()
    {
        var client = Client();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCUNSUB" + Guid.NewGuid().ToString("N")[..16];
        var ch = new Channel { YouTubeChannelId = marker, Name = "Unsub", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "unsub" + Guid.NewGuid().ToString("N")[..6], ChannelId = ch.Id, Title = "Kept", IsDownloaded = true };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        var del = await client.DeleteAsync($"/api/v1/channels/{ch.Id}");
        Assert.True(del.StatusCode == HttpStatusCode.OK, await del.Content.ReadAsStringAsync());

        using var scope2 = _factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var kept = await db2.Channels.AsNoTracking().FirstAsync(c => c.Id == ch.Id);
        Assert.False(kept.IsSubscribed);
        Assert.False(kept.IsEnabled);
        Assert.True(await db2.Videos.AnyAsync(x => x.Id == v.Id && x.ChannelId == ch.Id));

        var list = await client.GetAsync("/api/v1/channels");
        var body = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain(marker, body);
        var all = await client.GetAsync("/api/v1/channels?includeUnsubscribed=true");
        Assert.Contains(marker, await all.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Dashboard_Unwatched_Excludes_Duplicates()
    {
        var client = Client();
        var before = await (await client.GetAsync("/api/v1/dashboard")).Content.ReadFromJsonAsync<JsonDocument>();
        var beforeUnwatched = before!.RootElement.GetProperty("unwatchedVideos").GetInt64();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCUW" + Guid.NewGuid().ToString("N")[..18];
        var ch = new Channel { YouTubeChannelId = marker, Name = "UW", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var tag = Guid.NewGuid().ToString("N")[..6];
        // One countable video, one duplicate (must not count), one watched (must not count).
        db.Videos.Add(new Video { YouTubeVideoId = "uwn" + tag, ChannelId = ch.Id, Title = "Normal", IsDownloaded = true });
        db.Videos.Add(new Video
        {
            YouTubeVideoId = "uwd" + tag, ChannelId = ch.Id, Title = "Dup",
            IsDownloaded = true, IsDuplicate = true, DuplicateState = DuplicateState.Duplicate,
        });
        var watched = new Video { YouTubeVideoId = "uww" + tag, ChannelId = ch.Id, Title = "Watched", IsDownloaded = true };
        db.Videos.Add(watched);
        await db.SaveChangesAsync();
        db.PlaybackProgress.Add(new PlaybackProgress { VideoId = watched.Id, PositionSeconds = 10, DurationSeconds = 10, Percentage = 1, IsCompleted = true });
        await db.SaveChangesAsync();

        var after = await (await client.GetAsync("/api/v1/dashboard")).Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(beforeUnwatched + 1, after!.RootElement.GetProperty("unwatchedVideos").GetInt64());
    }

    [Fact]
    public async Task Diagnostics_Reports_Real_Provider_And_Scheduler()
    {
        var resp = await Client().GetAsync("/api/v1/diagnostics");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        var root = doc!.RootElement;
        // Testing env uses an isolated provider, but it must be reported truthfully.
        Assert.True(root.TryGetProperty("databaseProvider", out var prov) && !string.IsNullOrWhiteSpace(prov.GetString()));
        Assert.True(root.TryGetProperty("downloadConcurrency", out var dl) && dl.GetInt32() >= 1);
        Assert.True(root.TryGetProperty("liveRecordingConcurrency", out var live) && live.GetInt32() >= 1);
        Assert.True(root.TryGetProperty("schedulerStatus", out _));
        Assert.True(root.TryGetProperty("runningDownloads", out _));
        Assert.True(root.TryGetProperty("runningLiveRecordings", out _));
    }

    [Fact]
    public async Task DownloadLatestNow_Persists_Video_And_Queues_Download()
    {
        var client = Client();
        var channelId = "UC" + Guid.NewGuid().ToString("N")[..22];
        var uploads = YouTubeChannelResolver.UploadsPlaylistIdFor(channelId);
        var vid = "latest" + Guid.NewGuid().ToString("N")[..6];
        FakeYouTubeForApi.Uploads[uploads] = new List<PlaylistVideo> { new(vid, DateTimeOffset.UtcNow, "Latest Hit") };
        try
        {
            var create = await client.PostAsJsonAsync("/api/v1/channels", new { input = channelId, downloadLatestNow = true });
            var createBody = await create.Content.ReadAsStringAsync();
            Assert.True(create.StatusCode == HttpStatusCode.Created || create.StatusCode == HttpStatusCode.OK, createBody);

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            var video = await db.Videos.AsNoTracking().FirstOrDefaultAsync(v => v.YouTubeVideoId == vid);
            Assert.NotNull(video);
            Assert.True(await db.Jobs.AnyAsync(j => j.Type == JobType.DownloadVideo && j.VideoId == video!.Id
                && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting)));

            // Repeating for the same channel is rejected (already subscribed):
            // no duplicate channel and no duplicate video may appear.
            var again = await client.PostAsJsonAsync("/api/v1/channels", new { input = channelId, downloadLatestNow = true });
            Assert.True(again.StatusCode == HttpStatusCode.BadRequest || again.StatusCode == HttpStatusCode.Conflict, await again.Content.ReadAsStringAsync());
            using var scope2 = _factory.Services.CreateScope();
            var db2 = scope2.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
            Assert.Equal(1, await db2.Videos.CountAsync(v => v.YouTubeVideoId == vid));
        }
        finally
        {
            FakeYouTubeForApi.Uploads.TryRemove(uploads, out _);
        }
    }

    [Fact]
    public async Task Stored_Media_Paths_Are_Relative()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var vids = await db.Videos.AsNoTracking().Where(v => v.RelativeVideoPath != null || v.RelativeThumbnailPath != null).Take(200).ToListAsync();
        foreach (var v in vids)
        {
            foreach (var p in new[] { v.RelativeVideoPath, v.RelativeThumbnailPath })
            {
                if (p is null) continue;
                Assert.False(Path.IsPathRooted(p), p);
                Assert.DoesNotContain("..", p);
                Assert.DoesNotContain(":", p);
                Assert.DoesNotContain("\\", p);
            }
        }
        var resp = await Client().GetAsync("/api/v1/videos?pageSize=5");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("C:\\", body);
    }
}
