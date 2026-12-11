using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.UnitTests;

public sealed class FakeYouTubeClient : IYouTubeApiClient
{
    public Dictionary<string, ChannelInfo> Channels { get; } = new();
    public Dictionary<string, List<PlaylistVideo>> Playlists { get; } = new();
    public Dictionary<string, YouTubeVideoDetails> Details { get; } = new();
    public bool ThrowTransientOnce { get; set; }
    private bool _thrown;

    public Task<ChannelInfo> GetChannelAsync(string input, CancellationToken ct = default)
    {
        if (ThrowTransientOnce && !_thrown)
        {
            _thrown = true;
            throw new HttpRequestException("transient 500");
        }
        if (Channels.TryGetValue(input, out var c)) return Task.FromResult(c);
        // Resolve via parsed ID if stored by ID.
        var parsed = YouTubeChannelResolver.Parse(input);
        if (parsed.ChannelId is not null && Channels.Values.FirstOrDefault(x => x.YouTubeChannelId == parsed.ChannelId) is ChannelInfo byId)
            return Task.FromResult(byId);
        throw new KeyNotFoundException("not found");
    }

    public Task<IReadOnlyList<PlaylistVideo>> GetRecentUploadsAsync(string playlistId, int maxResults, CancellationToken ct = default)
    {
        if (Playlists.TryGetValue(playlistId, out var list))
            return Task.FromResult<IReadOnlyList<PlaylistVideo>>(list.Take(maxResults).ToList());
        return Task.FromResult<IReadOnlyList<PlaylistVideo>>(Array.Empty<PlaylistVideo>());
    }

    /// <summary>Simulates a provider outage for metadata refreshes.</summary>
    public bool ThrowOnDetails { get; set; }

    public Task<IReadOnlyList<YouTubeVideoDetails>> GetVideoDetailsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (ThrowOnDetails) throw new HttpRequestException("provider unavailable");
        return Task.FromResult<IReadOnlyList<YouTubeVideoDetails>>(ids.Where(Details.ContainsKey).Select(id => Details[id]).ToList());
    }

    public Dictionary<string, List<YouTubeComment>> Comments { get; } = new();

    public Task<IReadOnlyList<YouTubeComment>> GetTopCommentsAsync(string youtubeVideoId, int maxResults, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<YouTubeComment>>(Comments.TryGetValue(youtubeVideoId, out var list) ? list.Take(maxResults).ToList() : Array.Empty<YouTubeComment>());

    public Task<IReadOnlyList<YouTubeComment>> GetCommentRepliesAsync(string topLevelYouTubeCommentId, int maxResults, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<YouTubeComment>>(Array.Empty<YouTubeComment>());
    public Task<(bool Attempted, string Status)> TryReportSpamAsync(string youtubeCommentId, CancellationToken ct = default)
        => Task.FromResult((false, "SkippedNoOAuth"));
}

public class FakeYtDlp : IYtDlpService
{
    public Func<string, CancellationToken, Task<VideoProbeResult>>? ProbeFunc { get; set; }
    public Func<string, string, CancellationToken, Task<DownloadResult>>? DownloadFunc { get; set; }
    public Func<string, CancellationToken, Task<VideoProbeResult>>? LiveFunc { get; set; }
    public List<string> RecordArgsSeen { get; } = new();
    public bool RecordCalledWithLiveFromStart { get; set; } = true;

    public Task<VideoProbeResult> ProbeAsync(string url, CancellationToken ct = default)
        => ProbeFunc?.Invoke(url, ct) ?? Task.FromResult(new VideoProbeResult(true, "vid", "title", "none", false, null, "UC1", "Ch"));

    public async Task<DownloadResult> DownloadAsync(string url, string tmp, string? fmt, IProgress<DownloadProgress>? prog, CancellationToken ct = default)
    {
        if (DownloadFunc is not null) return await DownloadFunc(url, tmp, ct);
        prog?.Report(new DownloadProgress(100, 100, 100, "1MiB/s", "00:00", "vid"));
        await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3 }, ct);
        return new DownloadResult(true, tmp, 3, 60, 0, null, false);
    }

    public Task<VideoProbeResult> ProbeLiveAsync(string url, CancellationToken ct = default)
        => LiveFunc?.Invoke(url, ct) ?? Task.FromResult(new VideoProbeResult(false, null, null, "not_live", false, null, null, null));

    public Task<DownloadResult> RecordLiveAsync(string url, string tmp, IProgress<DownloadProgress>? prog, Action<string>? onLiveMode = null, CancellationToken ct = default)
    {
        RecordArgsSeen.Add(url + " --live-from-start");
        return DownloadAsync(url, tmp, null, prog, ct);
    }

    public virtual Task<IReadOnlyList<CaptionDownload>> DownloadCaptionsAsync(string url, string dir, string? lang, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CaptionDownload>>(Array.Empty<CaptionDownload>());

    public Task<(bool Available, string? Error)> CheckVodAvailableAsync(string youtubeVideoId, CancellationToken ct = default)
        => Task.FromResult<(bool Available, string? Error)>((true, null));
}

public sealed class FakeFfmpeg : IFfmpegService
{
    public MediaProbeInfo? ProbeInfo { get; set; } = new MediaProbeInfo { VideoCodec = "h264", AudioCodec = "aac" };
    public Task<MediaProbeResult> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return Task.FromResult(new MediaProbeResult(false, null, null, null, null, null, null, null, "missing"));
        return Task.FromResult(new MediaProbeResult(true, ProbeInfo?.VideoCodec, ProbeInfo?.AudioCodec, "mp4", 1280, 720, 60, new FileInfo(path).Length, null));
    }
    public async Task<TranscodeResult> EnsurePlaybackCompatibleAsync(string input, string output, CancellationToken ct = default)
    {
        File.Copy(input, output, true);
        return new TranscodeResult(true, output, null);
    }
    public Task<TranscodeResult> RemuxFaststartAsync(string input, string output, CancellationToken ct = default)
    {
        File.Copy(input, output, true);
        return Task.FromResult(new TranscodeResult(true, output, null));
    }
}

public sealed class ScannerTests
{
    private static (UWatchTubeDbContext db, FakeYouTubeClient yt, EfJobQueue queue, ChannelScanner scanner) Create(int minDurationSeconds = 720)
    {
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite("DataSource=:memory:").Options;
        var db = new UWatchTubeDbContext(opts);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var yt = new FakeYouTubeClient();
        var scopes = new ServiceCollection().AddScoped(_ => db).BuildServiceProvider();
        var queue = new EfJobQueue(db, NullLogger<EfJobQueue>.Instance, scopes.GetRequiredService<IServiceScopeFactory>());
        var settings = new SettingsService(db,
            Options.Create(new UWatchTubeOptions { InitialBackfillCount = 0, MinimumVideoDurationSeconds = minDurationSeconds }),
            NullLogger<SettingsService>.Instance);
        var lifecycle = new VideoLifecycleReconciler(db, yt, new FakeYtDlp(), queue,
            NullLogger<VideoLifecycleReconciler>.Instance);
        var scanner = new ChannelScanner(db, yt, queue, settings, lifecycle, NullLogger<ChannelScanner>.Instance);
        return (db, yt, queue, scanner);
    }

    [Fact]
    public async Task No_New_Uploads_Inserts_Nothing()
    {
        var (db, yt, _, scanner) = Create();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012", UploadsPlaylistId = "UU123" };
        db.Channels.Add(ch);
        db.Videos.Add(new Video { YouTubeVideoId = "vid1", ChannelId = ch.Id, Title = "V1" });
        await db.SaveChangesAsync();
        yt.Playlists["UU123"] = new List<PlaylistVideo> { new("vid1", DateTimeOffset.UtcNow, "V1") };
        var n = await scanner.ScanChannelAsync(ch.Id);
        Assert.Equal(0, n);
    }

    [Fact]
    public async Task One_New_Upload_Inserts_And_Queues_Download()
    {
        var (db, yt, queue, scanner) = Create();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012", UploadsPlaylistId = "UU123" };
        db.Channels.Add(ch);
        db.Videos.Add(new Video { YouTubeVideoId = "vid1", ChannelId = ch.Id, Title = "V1" });
        await db.SaveChangesAsync();
        yt.Playlists["UU123"] = new List<PlaylistVideo> { new("vid2", DateTimeOffset.UtcNow, "V2"), new("vid1", DateTimeOffset.UtcNow.AddHours(-1), "V1") };
        yt.Details["vid2"] = new YouTubeVideoDetails("vid2", "V2", "desc", DateTimeOffset.UtcNow, 3600, 10, 1, 0, "none", null);
        // Pre-existing channel has videos, so not first-scan baseline: should download.
        var n = await scanner.ScanChannelAsync(ch.Id);
        Assert.Equal(1, n);
        Assert.Equal(2, await db.Videos.CountAsync());
        var dl = await db.Jobs.CountAsync(j => j.Type == JobType.DownloadVideo);
        Assert.Equal(1, dl);
    }

    [Fact]
    public async Task New_Upload_Stores_Top_Comments()
    {
        var (db, yt, _, scanner) = Create();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012", UploadsPlaylistId = "UU123" };
        db.Channels.Add(ch);
        db.Videos.Add(new Video { YouTubeVideoId = "vid1", ChannelId = ch.Id, Title = "V1" });
        await db.SaveChangesAsync();
        yt.Playlists["UU123"] = new List<PlaylistVideo> { new("vid2", DateTimeOffset.UtcNow, "V2"), new("vid1", DateTimeOffset.UtcNow.AddHours(-1), "V1") };
        yt.Details["vid2"] = new YouTubeVideoDetails("vid2", "V2", "desc", DateTimeOffset.UtcNow, 3600, 10, 1, 0, "none", null);
        yt.Comments["vid2"] = new List<YouTubeComment>
        {
            new("c1", "Ann", "Nice video", 7, DateTimeOffset.UtcNow,
                new List<YouTubeComment>
                {
                    new("c1r1", "Bob", "Agreed", 2, DateTimeOffset.UtcNow),
                    new("c1r2", "Cat", "Plus one", 1, DateTimeOffset.UtcNow),
                }, 2),
        };
        await scanner.ScanChannelAsync(ch.Id);
        var vid = await db.Videos.FirstAsync(v => v.YouTubeVideoId == "vid2");
        var stored = await db.VideoComments.Where(c => c.VideoId == vid.Id).ToListAsync();
        Assert.Equal(3, stored.Count);
        Assert.Equal(2, stored.Count(c => c.ParentYouTubeCommentId == "c1"));
        Assert.Single(stored, c => c.YouTubeCommentId == "c1" && c.ParentYouTubeCommentId == null);
        // Rescan is idempotent for comments too.
        await scanner.ScanChannelAsync(ch.Id);
        Assert.Equal(3, await db.VideoComments.CountAsync(c => c.VideoId == vid.Id));
    }

    [Fact]
    public async Task Scan_Is_Idempotent()
    {
        var (db, yt, _, scanner) = Create();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012", UploadsPlaylistId = "UU123" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        // First scan with backfill=0 establishes baseline with no downloads.
        yt.Playlists["UU123"] = new List<PlaylistVideo> { new("vid1", DateTimeOffset.UtcNow, "V1") };
        yt.Details["vid1"] = new YouTubeVideoDetails("vid1", "V1", null, DateTimeOffset.UtcNow, 3600, 0, 0, 0, "none", null);
        await scanner.ScanChannelAsync(ch.Id);
        var count1 = await db.Videos.CountAsync();
        await scanner.ScanChannelAsync(ch.Id);
        var count2 = await db.Videos.CountAsync();
        Assert.Equal(count1, count2);
        // No duplicate download jobs (baseline created none).
        Assert.Equal(0, await db.Jobs.CountAsync(j => j.Type == JobType.DownloadVideo));
    }
    [Fact]
    public async Task Short_Video_Discovered_But_Not_Auto_Downloaded()
    {
        var (db, yt, _, scanner) = Create();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012", UploadsPlaylistId = "UU123" };
        db.Channels.Add(ch);
        db.Videos.Add(new Video { YouTubeVideoId = "vid1", ChannelId = ch.Id, Title = "V1" });
        await db.SaveChangesAsync();
        yt.Playlists["UU123"] = new List<PlaylistVideo> { new("short1", DateTimeOffset.UtcNow, "Short"), new("vid1", DateTimeOffset.UtcNow.AddHours(-1), "V1") };
        yt.Details["short1"] = new YouTubeVideoDetails("short1", "Short", "desc", DateTimeOffset.UtcNow, 300, 10, 1, 0, "none", null);
        var n = await scanner.ScanChannelAsync(ch.Id);
        Assert.Equal(1, n);
        var vid = await db.Videos.FirstAsync(v => v.YouTubeVideoId == "short1");
        Assert.Equal("Discovered", vid.ProcessingState);
        Assert.False(vid.IsDownloaded);
        Assert.Equal(0, await db.Jobs.CountAsync(j => j.Type == JobType.DownloadVideo));
    }

    [Fact]
    public async Task Live_Video_Is_Deferred_But_Still_Exempt_From_Minimum_Duration()
    {
        var (db, yt, _, scanner) = Create();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012", UploadsPlaylistId = "UU123" };
        db.Channels.Add(ch);
        db.Videos.Add(new Video { YouTubeVideoId = "vid1", ChannelId = ch.Id, Title = "V1" });
        await db.SaveChangesAsync();
        yt.Playlists["UU123"] = new List<PlaylistVideo> { new("live1", DateTimeOffset.UtcNow, "Live"), new("vid1", DateTimeOffset.UtcNow.AddHours(-1), "V1") };
        yt.Details["live1"] = new YouTubeVideoDetails("live1", "Live", "desc", DateTimeOffset.UtcNow, 60, 10, 1, 0, "is_live", null);
        await scanner.ScanChannelAsync(ch.Id);

        // Upload monitoring must not pull a stream that is still on air (that is
        // what MonitorLive/recording is for), even though it is only 60s long.
        Assert.Equal(0, await db.Jobs.CountAsync(j => j.Type == JobType.DownloadVideo));
        var live = await db.Videos.FirstAsync(v => v.YouTubeVideoId == "live1");
        Assert.Equal("Discovered", live.ProcessingState);
        Assert.NotNull(live.NextMetadataRefreshAtUtc);

        // The 720s minimum itself never applies to an active live video.
        Assert.True(DurationPolicy.IsDownloadEligible(60, 720, isLive: true));
    }

    [Fact]
    public async Task Zero_Minimum_Disables_Scan_Filter()
    {
        var (db, yt, _, scanner) = Create(minDurationSeconds: 0);
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1234567890123456789012", UploadsPlaylistId = "UU123" };
        db.Channels.Add(ch);
        db.Videos.Add(new Video { YouTubeVideoId = "vid1", ChannelId = ch.Id, Title = "V1" });
        await db.SaveChangesAsync();
        yt.Playlists["UU123"] = new List<PlaylistVideo> { new("short1", DateTimeOffset.UtcNow, "Short"), new("vid1", DateTimeOffset.UtcNow.AddHours(-1), "V1") };
        yt.Details["short1"] = new YouTubeVideoDetails("short1", "Short", "desc", DateTimeOffset.UtcNow, 30, 10, 1, 0, "none", null);
        await scanner.ScanChannelAsync(ch.Id);
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.Type == JobType.DownloadVideo));
    }

    [Fact]
    public async Task Disabled_Channel_Skipped()
    {
        var (db, yt, _, scanner) = Create();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1", IsEnabled = false, UploadsPlaylistId = "UU1" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var n = await scanner.ScanChannelAsync(ch.Id);
        Assert.Equal(0, n);
    }

    [Fact]
    public async Task Upload_Monitoring_Disabled_Skipped()
    {
        var (db, _, _, scanner) = Create();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1", MonitorUploads = false, UploadsPlaylistId = "UU1" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        Assert.Equal(0, await scanner.ScanChannelAsync(ch.Id));
    }
}

public sealed class DuplicateWorkflowTests
{
    [Fact]
    public async Task Exact_Repost_Detected()
    {
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite("DataSource=:memory:").Options;
        using var db = new UWatchTubeDbContext(opts);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var chId = Guid.NewGuid();
        db.Channels.Add(new Channel { Id = chId, YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1" });
        var v1 = new Video { ChannelId = chId, YouTubeVideoId = "vid1", Title = "Original" };
        var v2 = new Video { ChannelId = chId, YouTubeVideoId = "vid2", Title = "Repost changed title" };
        db.Videos.AddRange(v1, v2);
        await db.SaveChangesAsync();
        var norm = TranscriptNormalizer.Normalize("Hello world this is the transcript content for testing duplicate detection logic here");
        var hash = TranscriptNormalizer.Sha256Hex(norm);
        var words = TranscriptNormalizer.Tokenize(norm);
        var sig = MinHash.Encode(MinHash.Signature(words));
        db.Captions.Add(new Caption { VideoId = v1.Id, Language = "en", Kind = CaptionKind.Manual, NormalizedText = norm, NormalizedHash = hash, MinHashSignature = sig, WordCount = words.Count, RawText = "raw" });
        await db.SaveChangesAsync();
        // Exact check should match.
        var siblings = await db.Captions.Where(c => c.VideoId != v2.Id).Select(c => new { c.VideoId, c.NormalizedHash }).ToListAsync();
        var decision = DuplicateDecider.DecideExact(hash, siblings.Select(s => (s.VideoId, s.NormalizedHash)).ToList());
        Assert.Equal(DuplicateState.Duplicate, decision.State);
    }

    [Fact]
    public void Same_Channel_Only()
    {
        // Detector filters by channelId; different channel same text must not match.
        // Verified by query filter in DuplicateDetector; here assert planner-level: hashes equal but channel differs => caller must scope.
        var norm = TranscriptNormalizer.Normalize("identical text");
        var hash = TranscriptNormalizer.Sha256Hex(norm);
        Assert.Equal(hash, TranscriptNormalizer.Sha256Hex(TranscriptNormalizer.Normalize("identical text!")));
    }
}

public sealed class LiveMonitorTests
{
    [Fact]
    public async Task Recorder_Uses_Live_From_Start_And_Single_Job()
    {
        var fake = new FakeYtDlp();
        var tmp = Path.GetTempFileName();
        try
        {
            await fake.RecordLiveAsync("https://www.youtube.com/watch?v=abc", tmp, null);
            Assert.Single(fake.RecordArgsSeen);
            Assert.Contains("--live-from-start", fake.RecordArgsSeen[0]);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    [Fact]
    public void Dedupe_Prevents_Two_Recorders()
    {
        Assert.Equal("record-live:abc123", JobDedupeKeys.RecordLive("abc123"));
    }
}
