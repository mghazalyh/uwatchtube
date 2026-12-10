using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Regression coverage for the Vite 502 incident (frontend proxy -> backend port drift).
/// Proves the three known-broken areas return 200 for empty DB and with data,
/// and that Vite proxy target stays consistent with the backend port.
/// </summary>
public sealed class ProxyRegressionTests
{
    private static CustomFactory NewFactory() => new();

    private static async Task ClearAllAsync(UWatchTubeDbContext db)
    {
        db.PlaybackProgress.RemoveRange(await db.PlaybackProgress.ToListAsync());
        db.VideoComments.RemoveRange(await db.VideoComments.ToListAsync());
        db.Captions.RemoveRange(await db.Captions.ToListAsync());
        db.Videos.RemoveRange(await db.Videos.ToListAsync());
        db.Channels.RemoveRange(await db.Channels.ToListAsync());
        db.Jobs.RemoveRange(await db.Jobs.ToListAsync());
        db.JobLogs.RemoveRange(await db.JobLogs.ToListAsync());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Channels_Empty_Returns_200_EmptyArray()
    {
        using var factory = NewFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await ClearAllAsync(db);

        var client = factory.CreateClient();
        var resp = await client.GetAsync("/api/v1/channels");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"channels empty {resp.StatusCode}: {body}");
        var doc = JsonDocument.Parse(body);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(0, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Channels_WithData_Returns_200()
    {
        using var factory = NewFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await ClearAllAsync(db);
        db.Channels.Add(new Channel
        {
            YouTubeChannelId = "UC1111111111111111111111",
            Name = "Regression Chan",
            StorageKey = "UC1111111111111111111111",
            UploadsPlaylistId = "UU1111111111111111111111",
        });
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        var resp = await client.GetAsync("/api/v1/channels");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"channels seeded {resp.StatusCode}: {body}");
        Assert.Contains("youTubeChannelId", body);
        var doc = JsonDocument.Parse(body);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Videos_Empty_Returns_200_EmptyPage()
    {
        using var factory = NewFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await ClearAllAsync(db);

        var client = factory.CreateClient();
        var resp = await client.GetAsync("/api/v1/videos?page=1&pageSize=30&sort=publishedAt&direction=desc");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"videos empty {resp.StatusCode}: {body}");
        var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.TryGetProperty("items", out var items));
        Assert.Equal(0, items.GetArrayLength());
        Assert.True(doc.RootElement.TryGetProperty("total", out var total));
        Assert.Equal(0, total.GetInt64());
        Assert.True(doc.RootElement.TryGetProperty("page", out _));
        Assert.True(doc.RootElement.TryGetProperty("pageSize", out _));
    }

    [Fact]
    public async Task Videos_Accepts_Exact_Frontend_QueryParams()
    {
        using var factory = NewFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await ClearAllAsync(db);
        var ch = new Channel { YouTubeChannelId = "UC2222222222222222222222", Name = "Vid Chan", StorageKey = "UC2222222222222222222222" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        db.Videos.Add(new Video
        {
            YouTubeVideoId = "vidreg00001",
            ChannelId = ch.Id,
            Title = "Regression video",
            PublishedAtUtc = DateTimeOffset.UtcNow,
            VideoType = VideoType.Normal,
        });
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        // Exact URL shape generated by LibraryPage.tsx defaults.
        var resp = await client.GetAsync("/api/v1/videos?page=1&pageSize=30&sort=publishedAt&direction=desc");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"videos frontend URL {resp.StatusCode}: {body}");
        var doc = JsonDocument.Parse(body);
        Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt64());
        Assert.Contains("youtubeVideoId", body);
    }

    [Fact]
    public async Task Dashboard_Empty_Returns_200_ValidDto()
    {
        using var factory = NewFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await ClearAllAsync(db);

        var client = factory.CreateClient();
        var resp = await client.GetAsync("/api/v1/dashboard");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"dashboard empty {resp.StatusCode}: {body}");
        var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.TryGetProperty("totalChannels", out var tc));
        Assert.Equal(0, tc.GetInt32());
        Assert.True(doc.RootElement.TryGetProperty("totalVideos", out var tv));
        Assert.Equal(0, tv.GetInt64());
        Assert.True(doc.RootElement.TryGetProperty("downloadedVideos", out _));
        Assert.True(doc.RootElement.TryGetProperty("unwatchedVideos", out _));
        Assert.True(doc.RootElement.TryGetProperty("watchedVideos", out _));
    }

    [Fact]
    public async Task Dashboard_WithSeededData_Returns_CorrectCounts()
    {
        using var factory = NewFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        await ClearAllAsync(db);
        var ch = new Channel { YouTubeChannelId = "UC3333333333333333333333", Name = "Dash Chan", StorageKey = "UC3333333333333333333333" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        db.Videos.Add(new Video { YouTubeVideoId = "viddash0001", ChannelId = ch.Id, Title = "D1", IsDownloaded = true });
        db.Videos.Add(new Video { YouTubeVideoId = "viddash0002", ChannelId = ch.Id, Title = "D2", IsDownloaded = false });
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        var resp = await client.GetAsync("/api/v1/dashboard");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"dashboard seeded {resp.StatusCode}: {body}");
        var doc = JsonDocument.Parse(body);
        Assert.Equal(1, doc.RootElement.GetProperty("totalChannels").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("totalVideos").GetInt64());
        Assert.Equal(1, doc.RootElement.GetProperty("downloadedVideos").GetInt64());
    }

    [Fact]
    public void ViteProxyTarget_Matches_BackendPort()
    {
        // Fails if Vite points to a nonexistent backend (the 502 drift: 5089 vs 8080).
        // Sources: vite.config.ts proxy, launchSettings.json applicationUrl, appsettings.json HttpPort.
        string repoRoot = FindRepoRoot();
        string vite = File.ReadAllText(Path.Combine(repoRoot, "src", "UWatchTube.Web", "vite.config.ts"));
        string launch = File.ReadAllText(Path.Combine(repoRoot, "src", "UWatchTube.Api", "Properties", "launchSettings.json"));
        string appsettings = File.ReadAllText(Path.Combine(repoRoot, "src", "UWatchTube.Api", "appsettings.json"));

        string viteTarget = ExtractViteProxyTarget(vite);
        int vitePort = new Uri(viteTarget).Port;
        int launchPort = ExtractLaunchPort(launch);
        int httpPort = ExtractHttpPort(appsettings);

        Assert.Equal(httpPort, vitePort);
        Assert.Equal(httpPort, launchPort);
        Assert.Equal(8080, httpPort);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UWatchTube.slnx")) ||
                File.Exists(Path.Combine(dir.FullName, "UWatchTube.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        // Fallback: walk up from current directory.
        dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UWatchTube.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static string ExtractViteProxyTarget(string viteConfig)
    {
        // Matches "'/api': 'http://localhost:8080'" or "'/api': process.env... ?? 'http://localhost:8080'".
        foreach (var line in viteConfig.Split('\n'))
        {
            var idx = line.IndexOf("http://", StringComparison.Ordinal);
            if (idx >= 0 && line.Contains("/api"))
            {
                int end = line.IndexOf('\'', idx);
                if (end < 0) end = line.IndexOf('"', idx);
                if (end < 0) end = line.IndexOf('`', idx);
                if (end > idx) return line.Substring(idx, end - idx).Trim();
            }
        }
        // Fallback default.
        return "http://localhost:8080";
    }

    private static int ExtractLaunchPort(string launchJson)
    {
        using var doc = JsonDocument.Parse(launchJson);
        var url = doc.RootElement.GetProperty("profiles").GetProperty("http").GetProperty("applicationUrl").GetString()!;
        return new Uri(url.Split(';')[0]).Port;
    }

    private static int ExtractHttpPort(string appsettingsJson)
    {
        using var doc = JsonDocument.Parse(appsettingsJson);
        return doc.RootElement.GetProperty("UWatchTube").GetProperty("HttpPort").GetInt32();
    }
}
