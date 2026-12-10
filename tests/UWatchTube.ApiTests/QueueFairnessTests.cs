using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.ApiTests;

/// <summary>Queue fairness: honest job totals, flood visibility, orphan requeue.</summary>
public sealed class QueueFairnessTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public QueueFairnessTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    private sealed class FakeQueue : IJobQueue
    {
        public readonly List<(JobType Type, int Priority, string? Dedupe, Guid? VideoId)> Enqueued = new();
        public readonly HashSet<string> Active = new();
        public Task<Guid> EnqueueAsync(JobType type, int priority = 0, string? dedupeKey = null, Guid? channelId = null, Guid? videoId = null, string? payloadJson = null, int maxAttempts = 5, CancellationToken ct = default)
        {
            Enqueued.Add((type, priority, dedupeKey, videoId));
            if (dedupeKey is not null) Active.Add(dedupeKey);
            return Task.FromResult(Guid.NewGuid());
        }
        public Task<bool> HasActiveJobAsync(string dedupeKey, CancellationToken ct = default)
            => Task.FromResult(Active.Contains(dedupeKey));
        public Task<ClaimedJob?> ClaimNextAsync(string workerInstance, CancellationToken ct = default) => Task.FromResult<ClaimedJob?>(null);
        public Task<ClaimedJob?> ClaimNextAsync(string workerInstance, IReadOnlyCollection<JobType>? onlyTypes, IReadOnlyCollection<JobType>? excludeTypes, CancellationToken ct = default) => Task.FromResult<ClaimedJob?>(null);
        public Task CompleteAsync(Guid jobId, bool success, string? error = null, bool retry = false, TimeSpan? retryDelay = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeferAsync(Guid jobId, string reason, TimeSpan delay, CancellationToken ct = default) => Task.CompletedTask;
        public Task HeartbeatAsync(Guid jobId, double progressPercent = double.NaN, string? progressText = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task RequestCancelAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
        public Task AppendLogAsync(Guid jobId, string level, string message, string? dataJson, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> IsCancellationRequestedAsync(Guid jobId, CancellationToken ct = default) => Task.FromResult(false);
    }

    [Fact]
    public async Task JobStats_Reports_True_Totals_And_Floods()
    {
        var client = Client();
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var marker = "UCQF" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "QF" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "qf" + tag, ChannelId = ch.Id, Title = "QF " + tag, DurationSeconds = 3600 };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        db.Jobs.Add(new Job { Type = JobType.DownloadVideo, Status = JobStatus.Queued, Priority = 10, DedupeKey = "qf-a-" + tag, ChannelId = ch.Id, VideoId = v.Id, QueuedAtUtc = now, NextAttemptAtUtc = now });
        db.Jobs.Add(new Job { Type = JobType.DownloadVideo, Status = JobStatus.Queued, Priority = 10, DedupeKey = "qf-b-" + tag, ChannelId = ch.Id, VideoId = v.Id, QueuedAtUtc = now, NextAttemptAtUtc = now });
        db.Jobs.Add(new Job { Type = JobType.DetectDuplicate, Status = JobStatus.Succeeded, Priority = 0, DedupeKey = "qf-c-" + tag, QueuedAtUtc = now, NextAttemptAtUtc = now, CompletedAtUtc = now });
        await db.SaveChangesAsync();

        var stats = await client.GetFromJsonAsync<JsonDocument>("/api/v1/jobs/stats");
        Assert.True(stats!.RootElement.GetProperty("total").GetInt64() >= 3);
        Assert.True(stats.RootElement.GetProperty("activeDownloads").GetInt64() >= 2);
        var top = stats.RootElement.GetProperty("topVideosByActiveJobs").EnumerateArray().ToList();
        Assert.Contains(top, t => t.GetProperty("videoId").GetGuid() == v.Id && t.GetProperty("activeJobs").GetInt32() >= 2);

        // Filtered list finds buried rows with true totals, newest first.
        var list = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/jobs?videoId={v.Id}&pageSize=50");
        Assert.True(list!.RootElement.GetProperty("total").GetInt64() >= 2);
    }

    [Fact]
    public async Task Orphaned_Downloads_Requeued_With_Fifo_Priority()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var tag = Guid.NewGuid().ToString("N")[..6];
        var marker = "UCOR" + tag + Guid.NewGuid().ToString("N")[..14];
        var ch = new Channel { YouTubeChannelId = marker, Name = "OR" + tag, StorageKey = marker };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var old = DateTimeOffset.UtcNow.AddHours(-2);
        var orphan = new Video { YouTubeVideoId = "or1" + tag, ChannelId = ch.Id, Title = "OR One " + tag, DurationSeconds = 3600, ProcessingState = "QueuedForDownload", UpdatedAtUtc = old };
        var fresh = new Video { YouTubeVideoId = "or2" + tag, ChannelId = ch.Id, Title = "OR Two " + tag, DurationSeconds = 3600, ProcessingState = "QueuedForDownload", UpdatedAtUtc = DateTimeOffset.UtcNow };
        var done = new Video { YouTubeVideoId = "or3" + tag, ChannelId = ch.Id, Title = "OR Three " + tag, DurationSeconds = 3600, IsDownloaded = true, DownloadState = "Downloaded", ProcessingState = "Ready" };
        db.Videos.AddRange(orphan, fresh, done);
        await db.SaveChangesAsync();
        // Touch UpdatedAtUtc directly (Add/SaveChanges stamps now).
        db.Videos.Attach(orphan);
        orphan.UpdatedAtUtc = old;
        await db.SaveChangesAsync();

        var q = new FakeQueue();
        int n = await JobDispatcher.RequeueOrphanedDownloadsAsync(db, q,
            NullLogger<JobDispatcher>.Instance, 50, CancellationToken.None);
        Assert.Equal(1, n);
        var enq = Assert.Single(q.Enqueued);
        Assert.Equal(JobType.DownloadVideo, enq.Type);
        Assert.Equal(10, enq.Priority);
        Assert.Equal(orphan.Id, enq.VideoId);
    }
}
