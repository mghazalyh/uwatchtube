using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>
/// Partial captures are served as normal playable videos with their reason.
/// </summary>
public sealed class PartialCaptureApiTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public PartialCaptureApiTests(CustomFactory factory) => _factory = factory;

    [Fact]
    public async Task Partial_Capture_Served_With_Reason()
    {
        var client = _factory.CreateClient();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCPC" + tag + Guid.NewGuid().ToString("N")[..12];
        var ch = new Channel { YouTubeChannelId = marker, Name = "PC", StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video
        {
            YouTubeVideoId = "pc" + tag, ChannelId = ch.Id, Title = "Partial live",
            VideoType = VideoType.Live, LiveStatus = "was_live",
            ActualLiveStartAtUtc = DateTimeOffset.UtcNow.AddHours(-4),
            ActualLiveEndAtUtc = DateTimeOffset.UtcNow.AddHours(-1),
            DurationSeconds = 7200, IsDownloaded = true,
            DownloadState = "Downloaded", ProcessingState = "Ready",
            IsPartialCapture = true,
            CaptureNote = "ERROR: [youtube] xyz: This video has been removed for violating YouTube's Terms of Service",
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        var resp = await client.GetAsync($"/api/v1/videos?channelId={ch.Id}&watched=all");
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        var row = doc!.RootElement.GetProperty("items").EnumerateArray()
            .Single(e => e.GetProperty("youtubeVideoId").GetString() == v.YouTubeVideoId);
        Assert.True(row.GetProperty("isPartialCapture").GetBoolean());
        Assert.Contains("violating", row.GetProperty("captureNote").GetString());
    }
}
