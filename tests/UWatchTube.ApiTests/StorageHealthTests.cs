using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

public sealed class FakeMountInfoProvider : IMountInfoProvider
{
    public List<MountEntry> Entries { get; } = new();
    public bool SmbReachable { get; set; }
    public IReadOnlyList<MountEntry> GetMounts() => Entries;
    public bool IsSmbPortReachable(string host, TimeSpan timeout) => SmbReachable;
}

public sealed class StorageHealthTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uwt-storage-" + Guid.NewGuid().ToString("N"));

    public StorageHealthTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static UWatchTubeOptions MakeOptions(string media, bool requireNetwork, string identity = "test-root") => new()
    {
        MediaRoot = media,
        TempRoot = Path.Combine(media, ".temp"),
        StorageRequireNetworkMount = requireNetwork,
        StorageRootIdentity = identity,
        StorageMinimumFreeGb = 0,
        StorageMountScript = string.Empty,
        StorageHealthCheckSeconds = 60,
    };

    private static StorageHealthService Create(UWatchTubeOptions opts, FakeMountInfoProvider mounts)
        => new(Options.Create(opts), mounts, NullLogger<StorageHealthService>.Instance);

    [Fact]
    public void MountedShare_IsHealthy_AndBootstrapsSentinel()
    {
        var media = Path.Combine(_root, "media");
        Directory.CreateDirectory(media);
        var mounts = new FakeMountInfoProvider();
        mounts.Entries.Add(new MountEntry("//nas.local/Share", _root, "smbfs"));
        var health = Create(MakeOptions(media, requireNetwork: true), mounts);

        var snap = health.Refresh(force: true);
        Assert.Equal(StorageState.Healthy, snap.State);
        Assert.True(snap.IsWritable);
        Assert.True(snap.IdentityVerified);
        Assert.Equal("test-root", File.ReadAllText(Path.Combine(media, ".uwatchtube-root-id")));
        health.EnsureWritable();
    }

    [Fact]
    public void MissingMount_FailsClosed_AndNeverCreatesMediaRoot()
    {
        var media = Path.Combine(_root, "nas", "media");
        var health = Create(MakeOptions(media, requireNetwork: true), new FakeMountInfoProvider());

        var snap = health.Refresh(force: true);
        Assert.Equal(StorageState.MountMissing, snap.State);
        Assert.False(Directory.Exists(media));
        var ex = Assert.Throws<StorageUnavailableException>(health.EnsureWritable);
        Assert.Equal("nas_mount_missing", ex.Reason);
    }

    [Fact]
    public void LocalDirectoryAtMountPath_IsRejected_AndCountedAsStray()
    {
        var media = Path.Combine(_root, "media");
        Directory.CreateDirectory(Path.Combine(media, "UC1", "vid1"));
        File.WriteAllBytes(Path.Combine(media, "UC1", "vid1", "video.mp4"), new byte[16]);

        var snap = Create(MakeOptions(media, requireNetwork: true), new FakeMountInfoProvider()).Refresh(force: true);
        Assert.Equal(StorageState.MountMissing, snap.State);
        Assert.Equal(1, snap.StrayLocalEntries);
        Assert.False(File.Exists(Path.Combine(media, ".uwatchtube-root-id")));
        Assert.False(snap.IsWritable);
    }

    [Fact]
    public void SentinelMismatch_BlocksWrites_WithoutOverwriting()
    {
        var media = Path.Combine(_root, "media");
        Directory.CreateDirectory(media);
        var sentinel = Path.Combine(media, ".uwatchtube-root-id");
        File.WriteAllText(sentinel, "someone-elses-root");
        var mounts = new FakeMountInfoProvider();
        mounts.Entries.Add(new MountEntry("//nas.local/Share", _root, "smbfs"));

        var snap = Create(MakeOptions(media, requireNetwork: true), mounts).Refresh(force: true);
        Assert.Equal(StorageState.IdentityMismatch, snap.State);
        Assert.False(snap.SentinelOk);
        Assert.Equal("someone-elses-root", File.ReadAllText(sentinel));
    }

    [Fact]
    public void UnreachableSmb_ReportsMountMissing_AndKeepsRetrying()
    {
        var media = Path.Combine(_root, "media");
        var mounts = new FakeMountInfoProvider { SmbReachable = false };
        var health = Create(MakeOptions(media, requireNetwork: true), mounts);

        var first = health.Refresh(force: true);
        Assert.Equal(StorageState.MountMissing, first.State);
        Assert.False(first.SmbPortReachable);
        Assert.NotNull(first.NextRetryAt);
        // Recovery signalling is safe even when nothing is mounted.
        health.RequestRecovery("test");
        var second = health.Refresh(force: true);
        Assert.Equal(StorageState.MountMissing, second.State);
    }

    [Fact]
    public void VerificationFailure_DegradesStorage_ReadsAllowedWritesBlocked()
    {
        var media = Path.Combine(_root, "media");
        Directory.CreateDirectory(media);
        var mounts = new FakeMountInfoProvider();
        mounts.Entries.Add(new MountEntry("//nas.local/Share", _root, "smbfs"));
        var health = Create(MakeOptions(media, requireNetwork: true), mounts);

        Assert.Equal(StorageState.Healthy, health.Refresh(force: true).State);
        health.ReportVerification(false, "synthetic stream failed");
        var bad = health.Snapshot;
        Assert.Equal(StorageState.Degraded, bad.State);
        Assert.False(bad.IsWritable);
        Assert.True(bad.CanRead);
        Assert.Equal("storage_degraded", bad.Reason);
        Assert.Throws<StorageUnavailableException>(health.EnsureWritable);

        health.ReportVerification(true, "synthetic stream ok");
        var good = health.Snapshot;
        Assert.Equal(StorageState.Healthy, good.State);
        Assert.True(good.IsWritable);
        health.EnsureWritable();
    }

    [Fact]
    public async Task StorageService_RefusesWrites_WhenUnavailable()
    {
        var media = Path.Combine(_root, "nas", "media");
        var opts = MakeOptions(media, requireNetwork: true);
        var health = Create(opts, new FakeMountInfoProvider());
        var storage = new StorageService(Options.Create(opts), health, NullLogger<StorageService>.Instance);

        await Assert.ThrowsAsync<StorageUnavailableException>(() => storage.EnsureChannelDirectoryAsync("UC1"));
        await Assert.ThrowsAsync<StorageUnavailableException>(() => storage.EnsureVideoDirectoryAsync("UC1", "vid1"));
        await Assert.ThrowsAsync<StorageUnavailableException>(() => storage.MoveTempToFinalAsync("/tmp/nope.mp4", "UC1/vid1/video.mp4"));
        Assert.False(Directory.Exists(media));
    }
}

public sealed class StorageOutageApiTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public StorageOutageApiTests(CustomFactory factory) => _factory = factory;

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> OutageHost(FakeMountInfoProvider mounts) =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            var desc = services.SingleOrDefault(d => d.ServiceType == typeof(IMountInfoProvider));
            if (desc is not null) services.Remove(desc);
            services.AddSingleton<IMountInfoProvider>(mounts);
            services.Configure<UWatchTubeOptions>(o =>
            {
                o.StorageRequireNetworkMount = true;
                o.StorageMinimumFreeGb = 0;
                o.StorageMountScript = string.Empty;
                o.StorageHealthCheckSeconds = 1;
            });
        }));

    [Fact]
    public async Task Stream_Returns503_DuringMountOutage_AndListMarksStorageUnavailable()
    {
        var mounts = new FakeMountInfoProvider(); // no mounts at all
        using var host = OutageHost(mounts);
        var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var ch = new Channel { YouTubeChannelId = "UCOUT" + tag, Name = "Outage " + tag, StorageKey = "UCOUT" + tag };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video
        {
            YouTubeVideoId = "out" + tag, ChannelId = ch.Id, Title = "Outage " + tag,
            IsDownloaded = true, ProcessingState = "Ready", DownloadState = "Downloaded",
            RelativeVideoPath = $"{ch.StorageKey}/out{tag}/video.mp4", FileSizeBytes = 123,
            PublishedAtUtc = DateTimeOffset.UtcNow,
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        var res = await client.GetAsync($"/api/v1/videos/{v.Id}/stream");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal("storage_unavailable", body!.RootElement.GetProperty("code").GetString());
        Assert.Equal("nas_mount_missing", body.RootElement.GetProperty("details").GetProperty("reason").GetString());
        Assert.True(res.Headers.TryGetValues("Retry-After", out var retry));
        Assert.Contains("30", retry!);

        var detail = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/videos/{v.Id}");
        Assert.False(detail!.RootElement.GetProperty("video").GetProperty("mediaAvailable").GetBoolean());
        Assert.Equal("nas_mount_missing",
            detail.RootElement.GetProperty("video").GetProperty("mediaAvailabilityReason").GetString());

        // DB history must be preserved during the outage.
        var fresh = await db.Videos.AsNoTracking().FirstAsync(x => x.Id == v.Id);
        Assert.True(fresh.IsDownloaded);
    }

    [Fact]
    public async Task Stream_Returns404_WhenStorageVerifiedButFileMissing()
    {
        var media = Path.Combine(_factory.MediaRoot, "media");
        Directory.CreateDirectory(media);
        // Deterministic identity: the monitor may run concurrently in other
        // tests, so never rely on bootstrap timing here.
        File.WriteAllText(Path.Combine(media, ".uwatchtube-root-id"),
            "uwatchtube-media-root-v1|nas.local/Share|media");
        var mounts = new FakeMountInfoProvider();
        mounts.Entries.Add(new MountEntry("//nas.local/Share", _factory.MediaRoot, "smbfs"));
        using var host = OutageHost(mounts);
        var client = host.CreateClient();

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var ch = new Channel { YouTubeChannelId = "UCMIS" + tag, Name = "Missing " + tag, StorageKey = "UCMIS" + tag };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video
        {
            YouTubeVideoId = "mis" + tag, ChannelId = ch.Id, Title = "Missing " + tag,
            IsDownloaded = true, ProcessingState = "Ready", DownloadState = "Downloaded",
            RelativeVideoPath = $"{ch.StorageKey}/mis{tag}/video.mp4",
            PublishedAtUtc = DateTimeOffset.UtcNow,
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        var res = await client.GetAsync($"/api/v1/videos/{v.Id}/stream");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal("video_file_missing", body!.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task RecoveredMedia_IsAvailableAndStreams206_AfterMountReturns()
    {
        var mediaBase = Path.Combine(_factory.MediaRoot, "media");
        Directory.CreateDirectory(mediaBase);
        File.WriteAllText(Path.Combine(mediaBase, ".uwatchtube-root-id"),
            "uwatchtube-media-root-v1|nas.local/Share|media");
        var mounts = new FakeMountInfoProvider();
        mounts.Entries.Add(new MountEntry("//nas.local/Share", _factory.MediaRoot, "smbfs"));
        using var host = OutageHost(mounts);
        var client = host.CreateClient();

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var ch = new Channel { YouTubeChannelId = "UCREC" + tag, Name = "Recovered " + tag, StorageKey = "UCREC" + tag };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var bytes = new byte[8192];
        Random.Shared.NextBytes(bytes);
        var rel = $"{ch.StorageKey}/rec{tag}/video.mp4";
        var abs = Path.Combine(mediaBase, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        await File.WriteAllBytesAsync(abs, bytes);
        var v = new Video
        {
            YouTubeVideoId = "rec" + tag, ChannelId = ch.Id, Title = "Recovered " + tag,
            IsDownloaded = true, ProcessingState = "Ready", DownloadState = "Downloaded",
            RelativeVideoPath = rel, FileSizeBytes = bytes.Length,
            PublishedAtUtc = DateTimeOffset.UtcNow,
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();

        var detail = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/videos/{v.Id}");
        var dto = detail!.RootElement.GetProperty("video");
        Assert.True(dto.GetProperty("mediaAvailable").GetBoolean());
        Assert.Equal("available", dto.GetProperty("mediaAvailabilityReason").GetString());

        var range = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/videos/{v.Id}/stream");
        range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
        var res = await client.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal(2, (await res.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal($"bytes 0-1/{bytes.Length}", res.Content.Headers.ContentRange!.ToString());

        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/v1/videos/{v.Id}/stream"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
    }

    [Fact]
    public async Task DeferredJobs_WakeAutomatically_WhenVerifiedMountReturns()
    {
        var mounts = new FakeMountInfoProvider(); // starts missing
        using var host = OutageHost(mounts);
        _ = host.CreateClient(); // start the host + storage monitor

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var ch = new Channel { YouTubeChannelId = "UCWAK" + tag, Name = "Wake " + tag, StorageKey = "UCWAK" + tag };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video
        {
            YouTubeVideoId = "wak" + tag, ChannelId = ch.Id, Title = "Wake " + tag,
            ProcessingState = "QueuedForDownload", DownloadState = "Pending",
            PublishedAtUtc = DateTimeOffset.UtcNow,
        };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        var job = new Job
        {
            Type = JobType.DownloadVideo, Status = JobStatus.RetryWaiting, Priority = 10,
            ChannelId = ch.Id, VideoId = v.Id, DedupeKey = "wake-" + tag,
            CreatedAtUtc = DateTimeOffset.UtcNow, QueuedAtUtc = DateTimeOffset.UtcNow,
            NextAttemptAtUtc = DateTimeOffset.UtcNow.AddHours(1),
            LastError = "media_root_unavailable (nas_mount_missing): simulated outage",
            ProgressText = "Waiting for storage",
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();

        // Still parked while storage is missing.
        await Task.Delay(1500);
        Assert.Equal(JobStatus.RetryWaiting, (await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == job.Id)).Status);

        // Verified mount returns (sentinel bootstraps on first healthy poll).
        mounts.Entries.Add(new MountEntry("//nas.local/Share", _factory.MediaRoot, "smbfs"));

        Job? woken = null;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            woken = await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == job.Id);
            if (woken.Status == JobStatus.Queued) break;
        }
        Assert.NotNull(woken);
        Assert.Equal(JobStatus.Queued, woken!.Status);
        Assert.True(woken.NextAttemptAtUtc <= DateTimeOffset.UtcNow.AddSeconds(2));
    }
}
