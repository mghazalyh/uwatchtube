using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Video deletion (record / record+files) and the storage audit.
/// </summary>
public sealed class VideoDeleteAuditTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public VideoDeleteAuditTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    private string Media(params string[] parts) => Path.Combine(new[] { _factory.MediaRoot, "media" }.Concat(parts).ToArray());

    private async Task<(Channel ch, Video v)> SeedDownloadedAsync(UWatchTubeDbContext db, string tag, bool withFiles)
    {
        var marker = "UCVD" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "VD" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var ytid = "vd" + tag + Guid.NewGuid().ToString("N")[..8];
        var v = new Video
        {
            YouTubeVideoId = ytid, ChannelId = ch.Id, Title = "Deletable " + tag,
            DurationSeconds = 3600, IsDownloaded = true,
            DownloadState = "Downloaded", ProcessingState = "Ready",
            RelativeVideoPath = $"{marker}/{ytid}/video.mp4",
            RelativeThumbnailPath = $"{marker}/{ytid}/thumbnail.jpg",
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        db.Captions.Add(new Caption { VideoId = v.Id, Language = "en", Kind = CaptionKind.Manual, RelativePath = $"{marker}/{ytid}/captions.en.vtt", RawText = "x" });
        await db.SaveChangesAsync();
        if (withFiles)
        {
            Directory.CreateDirectory(Media("unused"));
            Directory.CreateDirectory(Path.GetDirectoryName(Media(marker, ytid, "video.mp4"))!);
            await File.WriteAllTextAsync(Media(marker, ytid, "video.mp4"), "media");
            await File.WriteAllTextAsync(Media(marker, ytid, "thumbnail.jpg"), "thumb");
            await File.WriteAllTextAsync(Media(marker, ytid, "captions.en.vtt"), "caps");
        }
        return (ch, v);
    }

    [Fact]
    public async Task Delete_Keeps_Files_By_Default()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var (_, v) = await SeedDownloadedAsync(db, "K" + tag, withFiles: true);

        var del = await client.DeleteAsync($"/api/v1/videos/{v.Id}");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        var doc = await del.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(doc!.RootElement.GetProperty("deleted").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("filesDeleted").GetInt32());

        using var verify = _factory.Services.CreateScope();
        var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        Assert.False(await db2.Videos.AnyAsync(x => x.Id == v.Id));
        Assert.True(File.Exists(Media(v.RelativeVideoPath!.Split('/'))));
    }

    [Fact]
    public async Task Delete_With_Media_Removes_Files_And_Row()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var (_, v) = await SeedDownloadedAsync(db, "M" + tag, withFiles: true);

        var del = await client.DeleteAsync($"/api/v1/videos/{v.Id}?deleteMedia=true");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        var doc = await del.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(3, doc!.RootElement.GetProperty("filesDeleted").GetInt32());

        using var verify = _factory.Services.CreateScope();
        var db2 = verify.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        Assert.False(await db2.Videos.AnyAsync(x => x.Id == v.Id));
        Assert.False(File.Exists(Media(v.RelativeVideoPath!.Split('/'))));
        Assert.False(File.Exists(Media(v.RelativeThumbnailPath!.Split('/'))));
    }

    [Fact]
    public async Task Delete_Missing_Video_Is_404()
    {
        var client = Client();
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/videos/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Audit_Lists_Orphans_And_Multi_File_Videos()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var (_, v) = await SeedDownloadedAsync(db, "A" + tag, withFiles: true);
        var parts = v.RelativeVideoPath!.Split('/');
        await File.WriteAllTextAsync(Media(parts[0], parts[1], "leftover.f137.mp4.part"), "frag");
        await File.WriteAllTextAsync(Media("stray-orphan.mp4"), "orphan");

        var resp = await client.GetAsync("/api/v1/diagnostics/storage-audit");
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        var orphans = doc!.RootElement.GetProperty("orphans").EnumerateArray().Select(e => e.GetProperty("relativePath").GetString()).ToList();
        Assert.Contains("stray-orphan.mp4", orphans);
        Assert.Contains($"{parts[0]}/{parts[1]}/leftover.f137.mp4.part", orphans);
        Assert.DoesNotContain(v.RelativeVideoPath, orphans);
        var multi = doc.RootElement.GetProperty("multiFile").EnumerateArray().ToList();
        var row = Assert.Single(multi, m => m.GetProperty("youtubeVideoId").GetString() == v.YouTubeVideoId);
        Assert.Contains(row.GetProperty("extraFiles").EnumerateArray().Select(e => e.GetProperty("relativePath").GetString()),
            p => p!.EndsWith("leftover.f137.mp4.part"));
    }

    [Fact]
    public async Task Audit_Skips_DotDirs_Subtitles_And_Nested_Temp()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var (_, v) = await SeedDownloadedAsync(db, "X" + tag, withFiles: true);
        var parts = v.RelativeVideoPath!.Split('/');
        // Legacy subtitle naming: belongs to the video, never flagged.
        await File.WriteAllTextAsync(Media(parts[0], parts[1], $"{parts[1]}.en.vtt"), "subs");
        // Out-of-band dot-directory: never flagged.
        Directory.CreateDirectory(Media(".emergency-live"));
        await File.WriteAllTextAsync(Media(".emergency-live", "manual-backup.mp4"), "backup");

        var resp = await client.GetAsync("/api/v1/diagnostics/storage-audit");
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        var orphans = doc!.RootElement.GetProperty("orphans").EnumerateArray().Select(e => e.GetProperty("relativePath").GetString()).ToList();
        Assert.DoesNotContain($"{parts[0]}/{parts[1]}/{parts[1]}.en.vtt", orphans);
        Assert.DoesNotContain(".emergency-live/manual-backup.mp4", orphans);
        var multi = doc.RootElement.GetProperty("multiFile").EnumerateArray().ToList();
        Assert.DoesNotContain(multi, m => m.GetProperty("youtubeVideoId").GetString() == v.YouTubeVideoId);
    }

    [Fact]
    public async Task Storage_Delete_Removes_File_Refuses_Traversal_And_Missing()
    {
        var client = Client();
        await File.WriteAllTextAsync(Media("todelete.tmp"), "x");
        var ok = await client.PostAsJsonAsync("/api/v1/diagnostics/storage/delete", new { relativePath = "todelete.tmp" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.False(File.Exists(Media("todelete.tmp")));

        var trav = await client.PostAsJsonAsync("/api/v1/diagnostics/storage/delete", new { relativePath = "../evil.mp4" });
        Assert.Equal(HttpStatusCode.BadRequest, trav.StatusCode);
        var missing = await client.PostAsJsonAsync("/api/v1/diagnostics/storage/delete", new { relativePath = "nope.mp4" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
