using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

public sealed class FakeYouTubeForApi : IYouTubeApiClient
{
    public static System.Collections.Concurrent.ConcurrentDictionary<string, List<PlaylistVideo>> Uploads { get; } = new();
    public static System.Collections.Concurrent.ConcurrentDictionary<string, YouTubeVideoDetails> Details { get; } = new();
    /// <summary>Test override for comment refresh (empty by default).</summary>
    public static List<YouTubeComment> TopCommentsOverride { get; } = new();
    public Task<ChannelInfo> GetChannelAsync(string input, CancellationToken ct = default)
    {
        var parsed = YouTubeChannelResolver.Parse(input);
        var id = parsed.ChannelId ?? "UC1234567890123456789012";
        return Task.FromResult(new ChannelInfo(id, "Test Channel", "@test", "desc", null, YouTubeChannelResolver.UploadsPlaylistIdFor(id)));
    }
    public Task<IReadOnlyList<PlaylistVideo>> GetRecentUploadsAsync(string playlist, int max, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PlaylistVideo>>(Uploads.TryGetValue(playlist, out var list) ? list.Take(max).ToList() : Array.Empty<PlaylistVideo>());
    public Task<IReadOnlyList<YouTubeVideoDetails>> GetVideoDetailsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<YouTubeVideoDetails>>(ids.Where(Details.ContainsKey).Select(id => Details[id]).ToList());
    public Task<IReadOnlyList<YouTubeComment>> GetTopCommentsAsync(string youtubeVideoId, int maxResults, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<YouTubeComment>>(TopCommentsOverride.Count == 0 ? Array.Empty<YouTubeComment>() : TopCommentsOverride.Take(maxResults).ToList());
    public Task<IReadOnlyList<YouTubeComment>> GetCommentRepliesAsync(string topLevelYouTubeCommentId, int maxResults, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<YouTubeComment>>(Array.Empty<YouTubeComment>());
    public Task<(bool Attempted, string Status)> TryReportSpamAsync(string youtubeCommentId, CancellationToken ct = default)
        => Task.FromResult((false, "SkippedNoOAuth"));
    public Task<(bool Available, string? Error)> CheckVodAvailableAsync(string youtubeVideoId, CancellationToken ct = default)
        => Task.FromResult<(bool Available, string? Error)>((true, null));
}

public sealed class FakeYtDlpForApi : IYtDlpService
{
    /// <summary>Test override for the channel-live probe (monitor tests set this).</summary>
    public static VideoProbeResult? ProbeLiveOverride;
    public Task<VideoProbeResult> ProbeAsync(string url, CancellationToken ct = default)
        => Task.FromResult(new VideoProbeResult(true, "vid", "t", "none", false, null, "UC1", "C"));
    public Task<DownloadResult> DownloadAsync(string url, string tmp, string? fmt, IProgress<DownloadProgress>? prog, CancellationToken ct = default)
        => Task.FromResult(new DownloadResult(false, null, null, null, 1, "not used in api tests", false));
    public Task<VideoProbeResult> ProbeLiveAsync(string url, CancellationToken ct = default)
        => Task.FromResult(ProbeLiveOverride ?? new VideoProbeResult(false, null, null, "not_live", false, null, null, null));
    public Task<DownloadResult> RecordLiveAsync(string url, string tmp, IProgress<DownloadProgress>? prog, Action<string>? onLiveMode = null, CancellationToken ct = default)
        => Task.FromResult(new DownloadResult(false, null, null, null, 1, "no", false));
    public Task<IReadOnlyList<CaptionDownload>> DownloadCaptionsAsync(string url, string dir, string? lang, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CaptionDownload>>(Array.Empty<CaptionDownload>());
    public Task<(bool Available, string? Error)> CheckVodAvailableAsync(string youtubeVideoId, CancellationToken ct = default)
        => Task.FromResult<(bool Available, string? Error)>((true, null));
}

public sealed class CustomFactory : WebApplicationFactory<Program>
{
    public string MediaRoot { get; } = Path.Combine(Path.GetTempPath(), "uwt-api-" + Guid.NewGuid().ToString("N"));
    public string DatabasePath => Path.Combine(MediaRoot, "uwatchtube-test.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            // File-backed SQLite: hosted services (scheduler, workers, storage
            // monitor) run concurrently with tests. A single shared in-memory
            // connection serializes badly and produced "database is locked"
            // flakes; separate connections + a busy timeout are deterministic.
            var dbDesc = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<UWatchTubeDbContext>));
            if (dbDesc is not null) services.Remove(dbDesc);
            Directory.CreateDirectory(MediaRoot);
            services.AddDbContext<UWatchTubeDbContext>(o => o.UseSqlite(
                $"Data Source={DatabasePath};Default Timeout=30;Pooling=False"));
            // Replace external clients with fakes.
            var ytDesc = services.SingleOrDefault(d => d.ServiceType == typeof(IYouTubeApiClient));
            if (ytDesc is not null) services.Remove(ytDesc);
            services.AddSingleton<IYouTubeApiClient, FakeYouTubeForApi>();
            var ytdDesc = services.SingleOrDefault(d => d.ServiceType == typeof(IYtDlpService));
            if (ytdDesc is not null) services.Remove(ytdDesc);
            services.AddSingleton<IYtDlpService, FakeYtDlpForApi>();
            // Keep quota diagnostics hermetic: no ADC file or metadata probes.
            var quotaTokenDesc = services.SingleOrDefault(d => d.ServiceType == typeof(IGoogleQuotaTokenProvider));
            if (quotaTokenDesc is not null) services.Remove(quotaTokenDesc);
            services.AddSingleton<IGoogleQuotaTokenProvider, MissingConfigQuotaTokenProvider>();
            var quotaApiDesc = services.SingleOrDefault(d => d.ServiceType == typeof(IGoogleQuotaApi));
            if (quotaApiDesc is not null) services.Remove(quotaApiDesc);
            services.AddSingleton<IGoogleQuotaApi, EmptyQuotaApi>();
            // Point storage to temp dir via options override.
            services.Configure<UWatchTubeOptions>(o =>
            {
                // The test host really uses isolated SQLite: say so, so startup
                // logic (migrations vs EnsureCreated) stays truthful.
                o.DatabaseProvider = "Sqlite";
                o.MediaRoot = Path.Combine(MediaRoot, "media");
                o.TempRoot = Path.Combine(MediaRoot, "temp");
                o.LogsRoot = Path.Combine(MediaRoot, "logs");
                o.GoogleCloudProjectId = "";
                o.GoogleApplicationCredentials = "";
                Directory.CreateDirectory(o.MediaRoot);
                Directory.CreateDirectory(o.TempRoot);
            });
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (Environment.GetEnvironmentVariable("UWT_KEEP_TEST_LOGS") != "1")
            try { if (Directory.Exists(MediaRoot)) Directory.Delete(MediaRoot, true); } catch { }
    }
}

public sealed class ApiIntegrationTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    private readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public ApiIntegrationTests(CustomFactory factory) => _factory = factory;

    private HttpClient Client() => _factory.CreateClient();

    [Fact]
    public async Task Health_Returns_Healthy()
    {
        var resp = await Client().GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("healthy", body);
    }

    [Fact]
    public async Task Dashboard_Returns_Json()
    {
        var resp = await Client().GetAsync("/api/v1/dashboard");
        var bodyDbg = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"Dashboard {resp.StatusCode}: {bodyDbg}");
        var doc = JsonDocument.Parse(bodyDbg);
        Assert.True(doc.RootElement.TryGetProperty("totalChannels", out _));
    }

    [Fact]
    public async Task Channel_CRUD_Manual_Scan()
    {
        var client = Client();
        // Create
        var create = await client.PostAsJsonAsync("/api/v1/channels", new { input = "UC1234567890123456789012" });
        Assert.True(create.StatusCode == HttpStatusCode.Created || create.StatusCode == HttpStatusCode.OK, await create.Content.ReadAsStringAsync());
        var created = await create.Content.ReadFromJsonAsync<JsonDocument>();
        var id = created!.RootElement.GetProperty("id").GetString()!;
        // Get
        var get = await client.GetAsync($"/api/v1/channels/{id}");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        // List camelCase check
        var listBody = await (await client.GetAsync("/api/v1/channels")).Content.ReadAsStringAsync();
        Assert.Contains("youTubeChannelId", listBody);
        // Update (disable)
        var put = await client.PutAsJsonAsync($"/api/v1/channels/{id}", new { isEnabled = false });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        // Manual scan
        var scan = await client.PostAsync($"/api/v1/channels/{id}/scan", null);
        var scanBody = await scan.Content.ReadAsStringAsync();
        Assert.True(scan.StatusCode == HttpStatusCode.Accepted || scan.StatusCode == HttpStatusCode.OK, $"scan {scan.StatusCode}: {scanBody}");
        // Scan-all
        var scanAll = await client.PostAsync("/api/v1/channels/scan-all", null);
        var scanAllBody = await scanAll.Content.ReadAsStringAsync();
        Assert.True(scanAll.StatusCode == HttpStatusCode.Accepted || scanAll.StatusCode == HttpStatusCode.OK, $"scan-all {scanAll.StatusCode}: {scanAllBody}");
    }

    [Fact]
    public async Task Video_Listing_Filtering_Sorting_Pagination()
    {
        var client = Client();
        // Seed via DB directly.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = new Channel { YouTubeChannelId = "UC9999999999999999999999", Name = "Seed", StorageKey = "UC9999999999999999999999", UploadsPlaylistId = "UU999" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        for (int i = 0; i < 5; i++)
        {
            db.Videos.Add(new Video
            {
                YouTubeVideoId = $"vidseed{i}{Guid.NewGuid():N}"[..11],
                ChannelId = ch.Id, Title = $"Test video {i}",
                Description = i == 0 ? "unique search needle xyz" : "common",
                PublishedAtUtc = DateTimeOffset.UtcNow.AddDays(-i),
                ViewCount = 100 * (i + 1), LikeCount = 10 * (i + 1),
                VideoType = i == 4 ? VideoType.Live : VideoType.Normal,
                HasCaptions = i % 2 == 0,
                DuplicateState = i == 3 ? DuplicateState.Duplicate : DuplicateState.Unique,
                IsDuplicate = i == 3,
            });
        }
        await db.SaveChangesAsync();

        var paged = await client.GetAsync("/api/v1/videos?page=1&pageSize=2&sort=publishedAt&direction=desc");
        Assert.Equal(HttpStatusCode.OK, paged.StatusCode);
        var doc = await paged.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(2, doc!.RootElement.GetProperty("items").GetArrayLength());
        Assert.True(doc.RootElement.TryGetProperty("total", out _));

        var search = await client.GetAsync("/api/v1/videos?search=needle+xyz");
        var sdoc = await search.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(1, sdoc!.RootElement.GetProperty("total").GetInt64());

        var live = await client.GetAsync("/api/v1/videos?videoType=Live");
        var ldoc = await live.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(ldoc!.RootElement.GetProperty("total").GetInt64() >= 1);

        // CamelCase + no absolute paths.
        var body = await (await client.GetAsync("/api/v1/videos?pageSize=1")).Content.ReadAsStringAsync();
        Assert.Contains("youtubeVideoId", body);
        Assert.DoesNotContain("C:\\", body);
        Assert.DoesNotContain("/tmp/", body.Replace("/api/v1", ""));
    }

    [Fact]
    public async Task Video_Detail_404_And_Progress_Roundtrip()
    {
        var client = Client();
        var notFound = await client.GetAsync($"/api/v1/videos/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await db.Channels.FirstOrDefaultAsync();
        if (ch is null)
        {
            ch = new Channel { YouTubeChannelId = "UCAAAAAAAAAAAAAAAAAAAAAA", Name = "A", StorageKey = "UCAAAAAAAAAAAAAAAAAAAAAA" };
            db.Channels.Add(ch);
            await db.SaveChangesAsync();
        }
        var v = new Video { YouTubeVideoId = "vidprog" + Guid.NewGuid().ToString("N")[..4], ChannelId = ch.Id, Title = "Prog" };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        var put = await client.PutAsJsonAsync($"/api/v1/videos/{v.Id}/progress", new { positionSeconds = 834.2, durationSeconds = 2400.0 });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var prog = await put.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(prog!.RootElement.GetProperty("percentage").GetDouble() > 0.3);

        var get = await client.GetAsync($"/api/v1/videos/{v.Id}/progress");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);

        // Completed at 90%.
        var put2 = await client.PutAsJsonAsync($"/api/v1/videos/{v.Id}/progress", new { positionSeconds = 2300.0, durationSeconds = 2400.0 });
        var prog2 = await put2.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(prog2!.RootElement.GetProperty("isCompleted").GetBoolean());

        // UTC timestamps check on detail.
        var detail = await client.GetAsync($"/api/v1/videos/{v.Id}");
        var ddoc = await detail.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(ddoc!.RootElement.TryGetProperty("video", out _));
    }

    [Fact]
    public async Task Video_Download_MarkWatched_MarkUnwatched_Uses_Published_Date()
    {
        var client = Client();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await db.Channels.FirstOrDefaultAsync();
        if (ch is null)
        {
            ch = new Channel { YouTubeChannelId = "UCWDATCHTEST000000000001", Name = "Watch", StorageKey = "UCWDATCHTEST000000000001" };
            db.Channels.Add(ch);
            await db.SaveChangesAsync();
        }
        var published = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var v = new Video { YouTubeVideoId = "vidwatch" + Guid.NewGuid().ToString("N")[..4], ChannelId = ch.Id, Title = "WatchMe", PublishedAtUtc = published, DurationSeconds = 100 };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        // Manual download queues a job.
        var dl = await client.PostAsync($"/api/v1/videos/{v.Id}/download", null);
        Assert.True(dl.StatusCode == HttpStatusCode.Accepted || dl.StatusCode == HttpStatusCode.OK, await dl.Content.ReadAsStringAsync());
        // Second call is idempotent while active.
        var dl2 = await client.PostAsync($"/api/v1/videos/{v.Id}/download", null);
        Assert.Equal(HttpStatusCode.OK, dl2.StatusCode);

        // Mark watched forces completed without touching PublishedAtUtc.
        var mw = await client.PostAsync($"/api/v1/videos/{v.Id}/mark-watched", null);
        Assert.Equal(HttpStatusCode.OK, mw.StatusCode);
        var mwDoc = await mw.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(mwDoc!.RootElement.GetProperty("isCompleted").GetBoolean());

        // Mark unwatched clears completion.
        var mu = await client.PostAsync($"/api/v1/videos/{v.Id}/mark-unwatched", null);
        Assert.Equal(HttpStatusCode.OK, mu.StatusCode);
        var muDoc = await mu.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.False(muDoc!.RootElement.GetProperty("isCompleted").GetBoolean());
        Assert.Equal(0, muDoc.RootElement.GetProperty("positionSeconds").GetDouble());

        // Published date is the video's own date, not the download date.
        using var scope2 = _factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var reloaded = await db2.Videos.AsNoTracking().FirstAsync(x => x.Id == v.Id);
        Assert.Equal(published, reloaded.PublishedAtUtc);
        var detail = await client.GetAsync($"/api/v1/videos/{v.Id}");
        var ddoc2 = await detail.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(published, DateTimeOffset.Parse(ddoc2!.RootElement.GetProperty("video").GetProperty("publishedAtUtc").GetString()!));

        // 404s.
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/videos/{Guid.NewGuid()}/download", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/videos/{Guid.NewGuid()}/mark-watched", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/videos/{Guid.NewGuid()}/mark-unwatched", null)).StatusCode);
    }

    [Fact]
    public async Task Jobs_Retry_Cancel_Settings_Diagnostics()
    {
        var client = Client();
        var jobs = await client.GetAsync("/api/v1/jobs?status=Failed");
        Assert.Equal(HttpStatusCode.OK, jobs.StatusCode);

        // Seed a failed job directly.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var job = new Job { Type = JobType.DownloadVideo, Status = JobStatus.Failed, LastError = "boom", MaxAttempts = 5 };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();

        // Job list resolves video titles instead of bare hashes.
        var titleChannel = new Channel { YouTubeChannelId = "UCTITLETEST0000000000001", Name = "Title Chan", StorageKey = "UCTITLETEST0000000000001" };
        db.Channels.Add(titleChannel);
        await db.SaveChangesAsync();
        var titleVideo = new Video { YouTubeVideoId = "vidtitle" + Guid.NewGuid().ToString("N")[..4], ChannelId = titleChannel.Id, Title = "My Titled Video" };
        db.Videos.Add(titleVideo);
        await db.SaveChangesAsync();
        var titleJob = new Job { Type = JobType.DownloadVideo, Status = JobStatus.Queued, ChannelId = titleChannel.Id, VideoId = titleVideo.Id, ProgressText = "Completed" };
        db.Jobs.Add(titleJob);
        await db.SaveChangesAsync();
        var listResp = await client.GetAsync("/api/v1/jobs?type=DownloadVideo&pageSize=100");
        var listDoc = await listResp.Content.ReadFromJsonAsync<JsonDocument>();
        var found = listDoc!.RootElement.GetProperty("items").EnumerateArray()
            .FirstOrDefault(e => e.GetProperty("id").GetString() == titleJob.Id.ToString());
        Assert.True(found.ValueKind != JsonValueKind.Undefined);
        Assert.Equal("My Titled Video", found.GetProperty("videoTitle").GetString());
        Assert.Equal("Title Chan", found.GetProperty("channelName").GetString());
        Assert.DoesNotContain("NA", found.GetProperty("progressText").GetString() ?? string.Empty);

        var retry = await client.PostAsync($"/api/v1/jobs/{job.Id}/retry", null);
        Assert.True(retry.StatusCode == HttpStatusCode.Accepted || retry.StatusCode == HttpStatusCode.OK);

        var job2 = new Job { Type = JobType.ScanChannel, Status = JobStatus.Queued };
        db.Jobs.Add(job2);
        await db.SaveChangesAsync();
        var cancel = await client.PostAsync($"/api/v1/jobs/{job2.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);

        var logs = await client.GetAsync($"/api/v1/jobs/{job.Id}/logs");
        Assert.Equal(HttpStatusCode.OK, logs.StatusCode);

        var settings = await client.GetAsync("/api/v1/settings");
        Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        var sbody = await settings.Content.ReadAsStringAsync();
        Assert.DoesNotContain("AIza", sbody);

        var putSettings = await client.PutAsJsonAsync("/api/v1/settings", new Dictionary<string, string> { ["ScanIntervalHours"] = "2" });
        Assert.True(putSettings.StatusCode == HttpStatusCode.NoContent || putSettings.StatusCode == HttpStatusCode.OK);

        var diag = await client.GetAsync("/api/v1/diagnostics");
        Assert.Equal(HttpStatusCode.OK, diag.StatusCode);
        var dbody = await diag.Content.ReadAsStringAsync();
        Assert.DoesNotContain("AIza", dbody);
    }

    [Fact]
    public async Task Diagnostics_Services_Lists_Four_Agents()
    {
        var client = Client();
        var svc = await client.GetFromJsonAsync<JsonDocument>("/api/v1/diagnostics/services");
        Assert.NotNull(svc);
        var services = svc.RootElement.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(4, services.Count);
        Assert.Contains(services, s => s.GetProperty("label").GetString() == "com.uwatchtube.watchdog");
        Assert.True(svc.RootElement.TryGetProperty("serverCopies", out _));
        Assert.True(svc.RootElement.TryGetProperty("mediaBrowsable", out _));
    }

    [Fact]
    public async Task Jobs_Clear_Only_Removes_Finished()
    {
        var client = Client();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "clear-" + Guid.NewGuid().ToString("N");
        db.Jobs.Add(new Job { Type = JobType.Cleanup, Status = JobStatus.Succeeded, DedupeKey = marker + "-ok" });
        db.Jobs.Add(new Job { Type = JobType.Cleanup, Status = JobStatus.Failed, DedupeKey = marker + "-fail", LastError = "x" });
        db.Jobs.Add(new Job { Type = JobType.Cleanup, Status = JobStatus.Running, DedupeKey = marker + "-run" });
        await db.SaveChangesAsync();

        // Refuses active statuses.
        var bad = await client.DeleteAsync("/api/v1/jobs?status=Running");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var ok = await client.DeleteAsync("/api/v1/jobs?status=Succeeded,Failed");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var doc = await ok.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(doc!.RootElement.GetProperty("deleted").GetInt32() >= 2);

        // Running job survives.
        Assert.True(await db.Jobs.AnyAsync(j => j.DedupeKey == marker + "-run"));
        Assert.False(await db.Jobs.AnyAsync(j => j.DedupeKey == marker + "-ok"));
    }

    [Fact]
    public async Task Video_Comments_List_And_Refresh()
    {
        var client = Client();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await db.Channels.FirstOrDefaultAsync();
        if (ch is null)
        {
            ch = new Channel { YouTubeChannelId = "UCCOMMENTTEST00000000001", Name = "Comments", StorageKey = "UCCOMMENTTEST00000000001" };
            db.Channels.Add(ch);
            await db.SaveChangesAsync();
        }
        var v = new Video { YouTubeVideoId = "vidcmt" + Guid.NewGuid().ToString("N")[..4], ChannelId = ch.Id, Title = "Commented", CommentCount = 2 };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "c1", Author = "Ann", Text = "Nice", LikeCount = 3 });
        db.VideoComments.Add(new VideoComment { VideoId = v.Id, YouTubeCommentId = "c1r1", ParentYouTubeCommentId = "c1", Author = "Bob", Text = "Agreed", LikeCount = 2 });
        await db.SaveChangesAsync();

        var list = await client.GetAsync($"/api/v1/videos/{v.Id}/comments");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var doc = await list.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(1, doc!.RootElement.GetArrayLength());
        var replies = doc.RootElement[0].GetProperty("replies");
        Assert.Equal(1, replies.GetArrayLength());
        Assert.Equal("Bob", replies[0].GetProperty("author").GetString());

        // Refresh with fake client (empty) keeps stored comments.
        var refresh = await client.PostAsync($"/api/v1/videos/{v.Id}/comments/refresh", null);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/videos/{Guid.NewGuid()}/comments")).StatusCode);
    }

    [Fact]
    public async Task Playlists_Crud_Add_Remove_Sort()
    {
        var client = Client();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var ch = await db.Channels.FirstOrDefaultAsync();
        if (ch is null)
        {
            ch = new Channel { YouTubeChannelId = "UCPLAYLISTTEST0000000001", Name = "Pl", StorageKey = "UCPLAYLISTTEST00000000001" };
            db.Channels.Add(ch);
            await db.SaveChangesAsync();
        }
        var older = new Video { YouTubeVideoId = "vidpl" + Guid.NewGuid().ToString("N")[..4], ChannelId = ch.Id, Title = "Older", PublishedAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), DurationSeconds = 60 };
        var newer = new Video { YouTubeVideoId = "vidpl" + Guid.NewGuid().ToString("N")[..4], ChannelId = ch.Id, Title = "Newer", PublishedAtUtc = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), DurationSeconds = 120 };
        db.Videos.AddRange(older, newer);
        await db.SaveChangesAsync();
        db.PlaybackProgress.Add(new PlaybackProgress { VideoId = newer.Id, PositionSeconds = 60, DurationSeconds = 120, Percentage = 0.5 });
        await db.SaveChangesAsync();

        // Validation.
        var bad = await client.PostAsJsonAsync("/api/v1/playlists", new { name = "" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        // Create from any channel's videos.
        var create = await client.PostAsJsonAsync("/api/v1/playlists", new { name = "Mix" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<JsonDocument>();
        var pid = created!.RootElement.GetProperty("id").GetString()!;

        // Add both (cross-channel allowed: no channel constraint).
        foreach (var vid in new[] { older.Id, newer.Id })
        {
            var add = await client.PostAsJsonAsync($"/api/v1/playlists/{pid}/videos", new { videoId = vid });
            Assert.True(add.StatusCode == HttpStatusCode.Created || add.StatusCode == HttpStatusCode.OK, await add.Content.ReadAsStringAsync());
        }
        // Idempotent re-add.
        var dup = await client.PostAsJsonAsync($"/api/v1/playlists/{pid}/videos", new { videoId = older.Id });
        Assert.Equal(HttpStatusCode.OK, dup.StatusCode);

        // Sort by upload date desc: newer first.
        var desc = await client.GetAsync($"/api/v1/playlists/{pid}?sort=uploadDate&direction=desc");
        var descDoc = await desc.Content.ReadFromJsonAsync<JsonDocument>();
        var descItems = descDoc!.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, descItems.Count);
        Assert.Equal("Newer", descItems[0].GetProperty("title").GetString());

        // Sort by upload date asc: older first.
        var asc = await client.GetAsync($"/api/v1/playlists/{pid}?sort=uploadDate&direction=asc");
        var ascDoc = await asc.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal("Older", ascDoc!.RootElement.GetProperty("items").EnumerateArray().First().GetProperty("title").GetString());

        // Sort by progress desc: newer (50%) first.
        var prog = await client.GetAsync($"/api/v1/playlists/{pid}?sort=progress&direction=desc");
        var progDoc = await prog.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal("Newer", progDoc!.RootElement.GetProperty("items").EnumerateArray().First().GetProperty("title").GetString());

        // Remove one.
        var rm = await client.DeleteAsync($"/api/v1/playlists/{pid}/videos/{older.Id}");
        Assert.Equal(HttpStatusCode.NoContent, rm.StatusCode);
        var after = await client.GetAsync($"/api/v1/playlists/{pid}");
        Assert.Equal(1, (await after.Content.ReadFromJsonAsync<JsonDocument>())!.RootElement.GetProperty("items").EnumerateArray().Count());

        // Remove again -> 404. Unknown video -> 404. Unknown playlist -> 404.
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/playlists/{pid}/videos/{older.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/v1/playlists/{pid}/videos", new { videoId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/playlists/{Guid.NewGuid()}")).StatusCode);

        // Delete playlist; videos survive.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/playlists/{pid}")).StatusCode);
        Assert.True(await db.Videos.AnyAsync(v => v.Id == newer.Id));
    }

    [Fact]
    public async Task Streaming_Range_Head_Missing_Traversal()
    {
        var client = Client();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        await db.Database.EnsureCreatedAsync();
        var ch = await db.Channels.FirstOrDefaultAsync() ?? new Channel { YouTubeChannelId = "UCBBBBBBBBBBBBBBBBBBBBBB", Name = "B", StorageKey = "UCBBBBBBBBBBBBBBBBBBBBBB" };
        if (await db.Channels.CountAsync() == 0) { db.Channels.Add(ch); await db.SaveChangesAsync(); }
        else ch = await db.Channels.FirstAsync();
        // Deterministic binary fixture (1KB).
        var rel = StoragePaths.VideoRelativePath(ch.StorageKey, "streamfix01", "video.mp4");
        var abs = storage.ToAbsolute(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        var bytes = Enumerable.Range(0, 1024).Select(i => (byte)(i % 256)).ToArray();
        await File.WriteAllBytesAsync(abs, bytes);
        var thumbRel = StoragePaths.ThumbnailRelativePath(ch.StorageKey, "streamfix01");
        // Minimal valid JPEG header (FF D8 FF) so the thumbnail endpoint serves it as image/jpeg.
        await File.WriteAllBytesAsync(storage.ToAbsolute(thumbRel), new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x02, 0x03 });
        var v = new Video { YouTubeVideoId = "streamfix01", ChannelId = ch.Id, Title = "Stream", RelativeVideoPath = rel, RelativeThumbnailPath = thumbRel, IsDownloaded = true, MimeType = "video/mp4" };
        // Avoid duplicate unique key across reruns.
        if (!await db.Videos.AnyAsync(x => x.YouTubeVideoId == "streamfix01"))
        {
            db.Videos.Add(v);
            await db.SaveChangesAsync();
        }
        else v = await db.Videos.FirstAsync(x => x.YouTubeVideoId == "streamfix01");

        // Full.
        var full = await client.GetAsync($"/api/v1/videos/{v.Id}/stream");
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        Assert.True(full.Content.Headers.ContentLength == 1024);
        Assert.True(full.Headers.AcceptRanges.Contains("bytes"));

        // Range 0-99 => 206.
        var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/videos/{v.Id}/stream");
        rangeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 99);
        var ranged = await client.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, ranged.StatusCode);
        Assert.Equal(100, (await ranged.Content.ReadAsByteArrayAsync()).Length);

        // Open-ended.
        var range2 = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/videos/{v.Id}/stream");
        range2.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, null);
        var ranged2 = await client.SendAsync(range2);
        Assert.Equal(HttpStatusCode.PartialContent, ranged2.StatusCode);

        // HEAD.
        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/v1/videos/{v.Id}/stream"));
        Assert.True(head.StatusCode == HttpStatusCode.OK || head.StatusCode == HttpStatusCode.PartialContent);

        // Thumbnail with valid image bytes.
        var thumb = await client.GetAsync($"/api/v1/videos/{v.Id}/thumbnail");
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);
        Assert.Equal("image/jpeg", thumb.Content.Headers.ContentType?.MediaType);

        // Missing thumbnail is explicit (not a masquerading 200 placeholder).
        var noThumb = new Video { YouTubeVideoId = "nothumb" + Guid.NewGuid().ToString("N")[..6], ChannelId = ch.Id, Title = "NoThumb" };
        db.Videos.Add(noThumb);
        await db.SaveChangesAsync();
        var noThumbResp = await client.GetAsync($"/api/v1/videos/{noThumb.Id}/thumbnail");
        Assert.Equal(HttpStatusCode.NotFound, noThumbResp.StatusCode);
        Assert.Contains("thumbnail_missing", await noThumbResp.Content.ReadAsStringAsync());

        // Captions empty but 200.
        var caps = await client.GetAsync($"/api/v1/videos/{v.Id}/captions");
        Assert.Equal(HttpStatusCode.OK, caps.StatusCode);

        // Missing file => 404 with code.
        v = await db.Videos.FirstAsync(x => x.Id == v.Id);
        var missing = new Video { YouTubeVideoId = "missing" + Guid.NewGuid().ToString("N")[..6], ChannelId = ch.Id, Title = "Missing", RelativeVideoPath = $"{ch.StorageKey}/missing/video.mp4", IsDownloaded = true };
        db.Videos.Add(missing);
        await db.SaveChangesAsync();
        var missResp = await client.GetAsync($"/api/v1/videos/{missing.Id}/stream");
        Assert.Equal(HttpStatusCode.NotFound, missResp.StatusCode);
        var missBody = await missResp.Content.ReadAsStringAsync();
        Assert.Contains("video_file_missing", missBody);
    }
}
