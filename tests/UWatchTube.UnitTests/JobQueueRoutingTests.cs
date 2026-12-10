using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.UnitTests;

/// <summary>
/// Queue routing and dedupe behavior (SQLite): download/live capacity pools
/// claim only their job types, general workers exclude both.
/// </summary>
public sealed class JobQueueRoutingTests
{
    private static (UWatchTubeDbContext db, EfJobQueue q) Create()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite(conn).Options;
        var db = new UWatchTubeDbContext(opts);
        db.Database.EnsureCreated();
        var scopes = new ServiceCollection().AddScoped(_ => db).BuildServiceProvider();
        return (db, new EfJobQueue(db, NullLogger<EfJobQueue>.Instance, scopes.GetRequiredService<IServiceScopeFactory>()));
    }

    [Fact]
    public async Task DownloadPool_Claims_Only_Downloads()
    {
        var (db, q) = Create();
        await q.EnqueueAsync(JobType.ScanChannel, 0, "scan-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        var dlId = await q.EnqueueAsync(JobType.DownloadVideo, 0, "dl-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        var claimed = await q.ClaimNextAsync("dl-pool", new[] { JobType.DownloadVideo }, null);
        Assert.NotNull(claimed);
        Assert.Equal(dlId, claimed!.JobId);
        Assert.Equal(JobType.DownloadVideo, claimed.Type);
        using (db) { }
    }

    [Fact]
    public async Task LivePool_Claims_Only_Live_Recordings()
    {
        var (_, q) = Create();
        await q.EnqueueAsync(JobType.DownloadVideo, 0, "dl-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        var liveId = await q.EnqueueAsync(JobType.RecordLiveStream, 100, "live-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        var claimed = await q.ClaimNextAsync("live-pool", new[] { JobType.RecordLiveStream }, null);
        Assert.NotNull(claimed);
        Assert.Equal(liveId, claimed!.JobId);
    }

    [Fact]
    public async Task GeneralPool_Excludes_Downloads_And_Live()
    {
        var (_, q) = Create();
        await q.EnqueueAsync(JobType.DownloadVideo, 0, "dl-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        await q.EnqueueAsync(JobType.RecordLiveStream, 100, "live-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        var scanId = await q.EnqueueAsync(JobType.ScanChannel, 0, "scan-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        var claimed = await q.ClaimNextAsync("gen", null, new[] { JobType.DownloadVideo, JobType.RecordLiveStream });
        Assert.NotNull(claimed);
        Assert.Equal(scanId, claimed!.JobId);
        Assert.Equal(JobType.ScanChannel, claimed.Type);
    }

    [Fact]
    public async Task Live_Not_Starved_When_Downloads_Pending()
    {
        var (_, q) = Create();
        await q.EnqueueAsync(JobType.DownloadVideo, 0, "dl1-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        await q.EnqueueAsync(JobType.DownloadVideo, 0, "dl2-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        var liveId = await q.EnqueueAsync(JobType.RecordLiveStream, 100, "live-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        // Simulate full download pool: both downloads claimed by dl workers.
        Assert.NotNull(await q.ClaimNextAsync("dl:0", new[] { JobType.DownloadVideo }, null));
        Assert.NotNull(await q.ClaimNextAsync("dl:1", new[] { JobType.DownloadVideo }, null));
        // Live pool still immediately gets the live job.
        var live = await q.ClaimNextAsync("live:0", new[] { JobType.RecordLiveStream }, null);
        Assert.NotNull(live);
        Assert.Equal(liveId, live!.JobId);
    }

    [Fact]
    public async Task Dedupe_Sequential_Double_Enqueue_Returns_Same_Job()
    {
        var (db, q) = Create();
        var key = "dup-" + Guid.NewGuid().ToString("N");
        var id1 = await q.EnqueueAsync(JobType.DownloadVideo, 0, key, null, null, null, 3);
        var id2 = await q.EnqueueAsync(JobType.DownloadVideo, 0, key, null, null, null, 3);
        Assert.Equal(id1, id2);
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.DedupeKey == key));
    }

    [Fact]
    public async Task Dedupe_Allows_Reuse_After_Completion()
    {
        var (db, q) = Create();
        var key = "reuse-" + Guid.NewGuid().ToString("N");
        var id1 = await q.EnqueueAsync(JobType.Cleanup, 0, key, null, null, null, 3);
        var claimed = await q.ClaimNextAsync("w1");
        Assert.NotNull(claimed);
        await q.CompleteAsync(claimed!.JobId, true, null, false, null);
        var id2 = await q.EnqueueAsync(JobType.Cleanup, 0, key, null, null, null, 3);
        Assert.NotEqual(id1, id2);
        Assert.Equal(2, await db.Jobs.CountAsync(j => j.DedupeKey == key));
    }
}
