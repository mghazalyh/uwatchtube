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
/// Regression coverage for the missing-thumbnails incident: format-aware
/// serving, explicit missing behavior, no path traversal, stable DTO URLs,
/// and the repair/verify job operations.
/// </summary>
public sealed class ThumbnailApiTests : IClassFixture<CustomFactory>
{
    private static readonly byte[] Jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05 };
    private static readonly byte[] Webp = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x20, 0x20 };

    private readonly CustomFactory _factory;
    public ThumbnailApiTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    private async Task<(Video video, string storageKey)> SeedVideoAsync(string youtubeId, byte[]? thumbBytes = null, string thumbFile = "thumbnail.jpg")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
        await db.Database.EnsureCreatedAsync();
        var ch = await db.Channels.FirstOrDefaultAsync();
        if (ch is null)
        {
            ch = new Channel { YouTubeChannelId = "UCTHUMBTEST0000000000001", Name = "Thumb", StorageKey = "UCTHUMBTEST0000000000001" };
            db.Channels.Add(ch);
            await db.SaveChangesAsync();
        }
        var v = new Video { YouTubeVideoId = youtubeId + Guid.NewGuid().ToString("N")[..4], ChannelId = ch.Id, Title = "Thumb " + youtubeId };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        if (thumbBytes is not null)
        {
            var rel = StoragePaths.VideoRelativePath(ch.StorageKey, v.YouTubeVideoId, thumbFile);
            var abs = storage.ToAbsolute(rel);
            Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
            await File.WriteAllBytesAsync(abs, thumbBytes);
            v.RelativeThumbnailPath = rel;
            v.ThumbnailState = ThumbnailState.Available;
            v.ThumbnailUpdatedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        return (v, ch.StorageKey);
    }

    [Fact]
    public async Task GetThumbnail_Jpeg_Returns_200_And_ImageJpeg()
    {
        var (v, _) = await SeedVideoAsync("jpeg01", Jpeg);
        var resp = await Client().GetAsync($"/api/v1/videos/{v.Id}/thumbnail");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("image/jpeg", resp.Content.Headers.ContentType?.MediaType);
        Assert.True((await resp.Content.ReadAsByteArrayAsync()).Length > 0);
    }

    [Fact]
    public async Task GetThumbnail_WebP_Returns_200_And_ImageWebP()
    {
        var (v, _) = await SeedVideoAsync("webp01", Webp, "thumbnail.webp");
        var resp = await Client().GetAsync($"/api/v1/videos/{v.Id}/thumbnail");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("image/webp", resp.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task GetThumbnail_MissingFile_Returns_404_With_Code()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var (v, key) = await SeedVideoAsync("miss01");
        v.RelativeThumbnailPath = $"{key}/{v.YouTubeVideoId}/thumbnail.jpg";
        v.ThumbnailState = ThumbnailState.Missing;
        await db.SaveChangesAsync();

        var resp = await Client().GetAsync($"/api/v1/videos/{v.Id}/thumbnail");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Contains("thumbnail_missing", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GetThumbnail_NoDbPath_Returns_404_With_Code()
    {
        var (v, _) = await SeedVideoAsync("nopath01");
        var resp = await Client().GetAsync($"/api/v1/videos/{v.Id}/thumbnail");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Contains("thumbnail_missing", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GetThumbnail_InvalidBytes_Returns_404_Not_Image()
    {
        var (v, _) = await SeedVideoAsync("bad01", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });
        var resp = await Client().GetAsync($"/api/v1/videos/{v.Id}/thumbnail");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task GetThumbnail_PathTraversal_Returns_404_Not_500()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var (v, _) = await SeedVideoAsync("trav01");
        v.RelativeThumbnailPath = "../../etc/passwd";
        await db.SaveChangesAsync();

        var resp = await Client().GetAsync($"/api/v1/videos/{v.Id}/thumbnail");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task VideoList_Exposes_ThumbnailApiUrl_And_State()
    {
        var (v, _) = await SeedVideoAsync("dto01", Jpeg);
        var resp = await Client().GetAsync("/api/v1/videos?pageSize=100");
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains($"/api/v1/videos/{v.Id}/thumbnail", body);
        Assert.Contains("thumbnailState", body);
        Assert.DoesNotContain("C:\\", body);
    }

    [Fact]
    public async Task RepairThumbnail_Enqueues_Job_And_Is_Idempotent_While_Active()
    {
        var (v, _) = await SeedVideoAsync("rep01");
        var first = await Client().PostAsync($"/api/v1/videos/{v.Id}/thumbnail/repair", null);
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.Accepted || first.StatusCode == HttpStatusCode.OK, firstBody);
        var second = await Client().PostAsync($"/api/v1/videos/{v.Id}/thumbnail/repair", null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains("already queued", await second.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Client().PostAsync($"/api/v1/videos/{Guid.NewGuid()}/thumbnail/repair", null)).StatusCode);
    }

    [Fact]
    public async Task VerifyLibrary_Enqueues_Job_And_Is_Idempotent_While_Active()
    {
        var first = await Client().PostAsync("/api/v1/diagnostics/verify-library", null);
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.Accepted || first.StatusCode == HttpStatusCode.OK, firstBody);
        var second = await Client().PostAsync("/api/v1/diagnostics/verify-library", null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
    }

    [Fact]
    public async Task Diagnostics_Includes_Thumbnail_Health_Counts()
    {
        var resp = await Client().GetAsync("/api/v1/diagnostics");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(doc!.RootElement.TryGetProperty("videosWithThumbnailMissing", out _));
        Assert.True(doc.RootElement.TryGetProperty("videosWithThumbnailFailed", out _));
        Assert.True(doc.RootElement.TryGetProperty("videosWithMediaMissing", out _));
        Assert.True(doc.RootElement.TryGetProperty("videosRequiringRepair", out _));
    }
}
