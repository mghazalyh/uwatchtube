using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Minimum-duration policy + Library (unwatched) / History (watched) queries.
/// </summary>
public sealed class LibraryDurationTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public LibraryDurationTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    private async Task<Channel> SeedChannelAsync(UWatchTubeDbContext db, string tag)
    {
        var marker = "UCLD" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "LD" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        return ch;
    }

    private static Video MkVideo(Channel ch, string tag, long? duration, VideoType type = VideoType.Normal, string? liveStatus = null, bool downloaded = true)
        => new()
        {
            YouTubeVideoId = "ld" + tag + Guid.NewGuid().ToString("N")[..8],
            ChannelId = ch.Id,
            Title = "Vid " + tag,
            VideoType = type,
            LiveStatus = liveStatus,
            DurationSeconds = duration,
            IsDownloaded = downloaded,
            DownloadState = downloaded ? "Downloaded" : "Pending",
            ProcessingState = downloaded ? "Ready" : "Discovered",
        };

    private async Task SetMinAsync(HttpClient client, int seconds)
    {
        var put = await client.PutAsJsonAsync("/api/v1/settings",
            new Dictionary<string, string?> { ["MinimumVideoDurationSeconds"] = seconds.ToString() });
        Assert.True(put.StatusCode == HttpStatusCode.NoContent, await put.Content.ReadAsStringAsync());
    }

    private static async Task<HashSet<string>> IdsAsync(HttpResponseMessage resp)
    {
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        return doc!.RootElement.GetProperty("items").EnumerateArray()
            .Select(e => e.GetProperty("youtubeVideoId").GetString()!).ToHashSet();
    }

    [Fact]
    public async Task Settings_Get_Never_Poisons_Connection_String()
    {
        // Regression: masking secrets must not mutate shared options; a
        // poisoned "***configured***" connection string kills every query.
        using var scope = _factory.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        var first = await settings.GetAsync();
        var original = first.SqlServerConnectionString;
        first.SqlServerConnectionString = "***configured***";
        first.YouTubeApiKey = "***configured***";
        var second = await settings.GetAsync();
        Assert.Equal(original, second.SqlServerConnectionString);

        var client = Client();
        var get = await client.GetFromJsonAsync<JsonDocument>("/api/v1/settings");
        var masked = get!.RootElement.GetProperty("sqlServerConnectionString").GetString();
        // Masked or empty — never a real secret, and serving it poisons nothing.
        Assert.True(masked == "" || masked == "***configured***");
        // App still serves database endpoints afterwards.
        var channels = await client.GetAsync("/api/v1/channels");
        Assert.Equal(HttpStatusCode.OK, channels.StatusCode);
    }

    [Fact]
    public async Task Settings_Expose_Default_720_And_Update_Persists()
    {
        var client = Client();
        var get = await client.GetFromJsonAsync<JsonDocument>("/api/v1/settings");
        Assert.Equal(720, get!.RootElement.GetProperty("minimumVideoDurationSeconds").GetInt32());
        await SetMinAsync(client, 1200);
        var get2 = await client.GetFromJsonAsync<JsonDocument>("/api/v1/settings");
        Assert.Equal(1200, get2!.RootElement.GetProperty("minimumVideoDurationSeconds").GetInt32());
        await SetMinAsync(client, 720);
    }

    [Fact]
    public async Task Library_Defaults_Unwatched_History_WatchedOnly()
    {
        var client = Client();
        await SetMinAsync(client, 0); // disable duration filter for this test
        try
        {
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await SeedChannelAsync(db, "W" + tag);
        var un = MkVideo(ch, "un" + tag, 3600);
        var wa = MkVideo(ch, "wa" + tag, 3600);
        var part = MkVideo(ch, "pa" + tag, 3600);
        db.Videos.AddRange(un, wa, part);
        await db.SaveChangesAsync();
        db.PlaybackProgress.Add(new PlaybackProgress { VideoId = wa.Id, PositionSeconds = 10, DurationSeconds = 10, Percentage = 1, IsCompleted = true, CompletedAtUtc = DateTimeOffset.UtcNow });
        db.PlaybackProgress.Add(new PlaybackProgress { VideoId = part.Id, PositionSeconds = 5, DurationSeconds = 100, Percentage = 0.05, IsCompleted = false });
        await db.SaveChangesAsync();

        var lib = await IdsAsync(await client.GetAsync($"/api/v1/videos?channelId={ch.Id}"));
        Assert.Contains(un.YouTubeVideoId, lib);
        Assert.Contains(part.YouTubeVideoId, lib);
        Assert.DoesNotContain(wa.YouTubeVideoId, lib);

        var hist = await IdsAsync(await client.GetAsync($"/api/v1/videos?channelId={ch.Id}&watched=true"));
        Assert.Contains(wa.YouTubeVideoId, hist);
        Assert.DoesNotContain(un.YouTubeVideoId, hist);
        Assert.DoesNotContain(part.YouTubeVideoId, hist);

        var all = await IdsAsync(await client.GetAsync($"/api/v1/videos?channelId={ch.Id}&watched=all"));
        Assert.Contains(un.YouTubeVideoId, all);
        Assert.Contains(wa.YouTubeVideoId, all);
        }
        finally { await SetMinAsync(client, 720); }
    }

    [Fact]
    public async Task Short_Videos_Hidden_From_Library_And_History_Live_Exempt()
    {
        var client = Client();
        await SetMinAsync(client, 720);
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await SeedChannelAsync(db, "S" + tag);
        var shortUn = MkVideo(ch, "su" + tag, 300);
        var shortWa = MkVideo(ch, "sw" + tag, 300);
        var longUn = MkVideo(ch, "lu" + tag, 3600);
        var longWa = MkVideo(ch, "lw" + tag, 3600);
        var liveShort = MkVideo(ch, "ls" + tag, 60, VideoType.Live, "is_live");
        db.Videos.AddRange(shortUn, shortWa, longUn, longWa, liveShort);
        await db.SaveChangesAsync();
        db.PlaybackProgress.Add(new PlaybackProgress { VideoId = shortWa.Id, PositionSeconds = 1, DurationSeconds = 1, Percentage = 1, IsCompleted = true, CompletedAtUtc = DateTimeOffset.UtcNow });
        db.PlaybackProgress.Add(new PlaybackProgress { VideoId = longWa.Id, PositionSeconds = 1, DurationSeconds = 1, Percentage = 1, IsCompleted = true, CompletedAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var lib = await IdsAsync(await client.GetAsync($"/api/v1/videos?channelId={ch.Id}"));
        Assert.DoesNotContain(shortUn.YouTubeVideoId, lib);
        Assert.Contains(longUn.YouTubeVideoId, lib);
        Assert.Contains(liveShort.YouTubeVideoId, lib); // live exempt

        var hist = await IdsAsync(await client.GetAsync($"/api/v1/videos?channelId={ch.Id}&watched=true"));
        Assert.DoesNotContain(shortWa.YouTubeVideoId, hist);
        Assert.Contains(longWa.YouTubeVideoId, hist);
    }

    [Fact]
    public async Task Pagination_Totals_Reflect_Server_Filtering()
    {
        var client = Client();
        await SetMinAsync(client, 720);
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await SeedChannelAsync(db, "P" + tag);
        var vids = Enumerable.Range(0, 5)
            .Select(i => MkVideo(ch, $"p{i}" + tag, i < 3 ? 3600 : 100))
            .ToList();
        db.Videos.AddRange(vids);
        await db.SaveChangesAsync();

        var resp = await client.GetAsync($"/api/v1/videos?channelId={ch.Id}&pageSize=10");
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(3, doc!.RootElement.GetProperty("total").GetInt64());
        Assert.Equal(3, doc.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Lowering_Minimum_Readmits_Videos()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await SeedChannelAsync(db, "R" + tag);
        var v = MkVideo(ch, "re" + tag, 300);
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        try
        {
        await SetMinAsync(client, 3600);
        var hidden = await IdsAsync(await client.GetAsync($"/api/v1/videos?channelId={ch.Id}"));
        Assert.DoesNotContain(v.YouTubeVideoId, hidden);

        await SetMinAsync(client, 120);
        var shown = await IdsAsync(await client.GetAsync($"/api/v1/videos?channelId={ch.Id}"));
        Assert.Contains(v.YouTubeVideoId, shown);
        }
        finally { await SetMinAsync(client, 720); }
    }

    [Fact]
    public async Task Manual_Download_Rejects_Known_Short_Allows_Others()
    {
        var client = Client();
        await SetMinAsync(client, 720);
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await SeedChannelAsync(db, "M" + tag);
        var sh = MkVideo(ch, "sh" + tag, 300);
        var unk = MkVideo(ch, "uk" + tag, null);
        db.Videos.AddRange(sh, unk);
        await db.SaveChangesAsync();

        var rej = await client.PostAsync($"/api/v1/videos/{sh.Id}/download", null);
        Assert.Equal(HttpStatusCode.OK, rej.StatusCode);
        var rejDoc = await rej.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.False(rejDoc!.RootElement.GetProperty("queued").GetBoolean());
        Assert.Contains("Skipped:", rejDoc.RootElement.GetProperty("message").GetString());
        using var scope2 = _factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        Assert.Equal(0, await db2.Jobs.CountAsync(j => j.VideoId == sh.Id && j.Type == JobType.DownloadVideo));

        var ok = await client.PostAsync($"/api/v1/videos/{unk.Id}/download", null);
        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
    }

    [Fact]
    public async Task Download_Gate_Resolves_Unknown_Then_Enforces()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        await settings.UpdateAsync(new Dictionary<string, string?> { ["MinimumVideoDurationSeconds"] = "720" });
        var api = scope.ServiceProvider.GetRequiredService<IYouTubeApiClient>();
        var log = NullLogger.Instance;
        var ch = await SeedChannelAsync(db, "G" + tag);

        // Unknown + API says long → resolved and allowed.
        var v1 = MkVideo(ch, "g1" + tag, null, downloaded: false);
        db.Videos.Add(v1);
        await db.SaveChangesAsync();
        FakeYouTubeForApi.Details[v1.YouTubeVideoId] = new YouTubeVideoDetails(v1.YouTubeVideoId, "T", null, null, 3600, null, null, null, "none", null);
        try
        {
            var r1 = await DownloadDurationGate.CheckAsync(db, settings, api, new FakeYtDlpForApi(), v1, log, CancellationToken.None);
            Assert.Equal(DownloadGateOutcome.Allowed, r1.Outcome);
            Assert.Equal(3600, v1.DurationSeconds);

            // Unknown + API says short → skipped with clear message, re-evaluable state.
            var v2 = MkVideo(ch, "g2" + tag, null, downloaded: false);
            db.Videos.Add(v2);
            await db.SaveChangesAsync();
            FakeYouTubeForApi.Details[v2.YouTubeVideoId] = new YouTubeVideoDetails(v2.YouTubeVideoId, "T", null, null, 300, null, null, null, "none", null);
            var r2 = await DownloadDurationGate.CheckAsync(db, settings, api, new FakeYtDlpForApi(), v2, log, CancellationToken.None);
            Assert.Equal(DownloadGateOutcome.ConfirmedShort, r2.Outcome);
            Assert.Contains("confirmed short", r2.Message);
            Assert.Equal("Discovered", v2.ProcessingState);

            // Live with unknown duration → exempt without API lookup.
            var v3 = MkVideo(ch, "g3" + tag, null, VideoType.Live, "is_live", downloaded: false);
            db.Videos.Add(v3);
            await db.SaveChangesAsync();
            var r3 = await DownloadDurationGate.CheckAsync(db, settings, api, new FakeYtDlpForApi(), v3, log, CancellationToken.None);
            Assert.Equal(DownloadGateOutcome.Allowed, r3.Outcome);
        }
        finally
        {
            FakeYouTubeForApi.Details.TryRemove(v1.YouTubeVideoId, out _);
        }
    }
}
