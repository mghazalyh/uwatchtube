using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;
using Xunit;

namespace UWatchTube.IntegrationTests;

/// <summary>
/// REAL SQL Server concurrency coverage. These tests run ONLY against a
/// dedicated test database and refuse to touch anything else: the connection
/// string database name must contain "test", otherwise every test skips.
/// They never run destructive operations against the user database.
/// </summary>
public sealed class SqlJobConcurrencyTests
{
    private static string? ConnectionString =>
        Environment.GetEnvironmentVariable("TEST_SQLSERVER_CONNECTION_STRING");

    private static bool IsTestDatabase()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)) return false;
        try
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(ConnectionString);
            return builder.InitialCatalog.Contains("test", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void RequireTestDatabase()
    {
        Skip.IfNot(!string.IsNullOrWhiteSpace(ConnectionString), "TEST_SQLSERVER_CONNECTION_STRING not set.");
        Skip.IfNot(IsTestDatabase(),
            $"Refusing to run concurrency tests: database is not a test database (connection targets a non-test catalog).");
    }

    private static DbContextOptions<UWatchTubeDbContext> Options()
    {
        RequireTestDatabase();
        return new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlServer(ConnectionString!).Options;
    }

    [SkippableFact]
    public async Task AtomicClaim_ExactlyOneWinner_Repeated()
    {
        RequireTestDatabase();
        // Repeat to catch flaky races: one job, many concurrent claimers.
        for (int round = 0; round < 5; round++)
        {
            using var seed = new UWatchTubeDbContext(Options());
            await seed.Database.MigrateAsync();
            var seedSf = new ServiceCollection().AddScoped(_ => new UWatchTubeDbContext(Options())).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
            var seedQ = new EfJobQueue(seed, NullLogger<EfJobQueue>.Instance, seedSf);
            var dedupe = "race-claim-" + Guid.NewGuid().ToString("N");
            var jobId = await seedQ.EnqueueAsync(JobType.Cleanup, 0, dedupe, null, null, null, 3);

            var tasks = Enumerable.Range(0, 8).Select(i =>
            {
                var db = new UWatchTubeDbContext(Options());
                var sf = new ServiceCollection().AddScoped(_ => new UWatchTubeDbContext(Options())).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var q = new EfJobQueue(db, NullLogger<EfJobQueue>.Instance, sf);
                return q.ClaimNextAsync("racer-" + i).ContinueWith(t =>
                {
                    var r = t.IsCompletedSuccessfully ? t.Result : null;
                    db.Dispose();
                    return r;
                });
            }).ToArray();
            var results = await Task.WhenAll(tasks);
            var winners = results.Where(r => r is not null && r.JobId == jobId).ToList();
            Assert.True(winners.Count == 1, $"Round {round}: exactly one winner expected, got {winners.Count}");
            Assert.Equal(1, winners[0]!.AttemptCount);

            using var verify = new UWatchTubeDbContext(Options());
            var row = await verify.Jobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.Equal(JobStatus.Running, row.Status);
            Assert.Equal(1, row.AttemptCount);
            await verify.Database.ExecuteSqlRawAsync("DELETE FROM [JobLogs] WHERE [JobId] = {0}", jobId);
            await verify.Database.ExecuteSqlRawAsync("DELETE FROM [Jobs] WHERE [Id] = {0}", jobId);
        }
    }

    [SkippableFact]
    public async Task ConcurrentEnqueue_SameDedupe_SingleActiveRow()
    {
        RequireTestDatabase();
        using var seed = new UWatchTubeDbContext(Options());
        await seed.Database.MigrateAsync();
        var dedupe = "race-enqueue-" + Guid.NewGuid().ToString("N");
        var tasks = Enumerable.Range(0, 8).Select(async i =>
        {
            using var db = new UWatchTubeDbContext(Options());
            var sf = new ServiceCollection().AddScoped(_ => new UWatchTubeDbContext(Options())).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var q = new EfJobQueue(db, NullLogger<EfJobQueue>.Instance, sf);
            return await q.EnqueueAsync(JobType.DownloadVideo, 0, dedupe, null, null, null, 3);
        }).ToArray();
        var ids = await Task.WhenAll(tasks);
        Assert.Single(ids.Distinct());
        using var verify = new UWatchTubeDbContext(Options());
        Assert.Equal(1, await verify.Jobs.CountAsync(j => j.DedupeKey == dedupe
            && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.RetryWaiting)));
        var id = ids[0];
        await verify.Database.ExecuteSqlRawAsync("DELETE FROM [JobLogs] WHERE [JobId] = {0}", id);
        await verify.Database.ExecuteSqlRawAsync("DELETE FROM [Jobs] WHERE [Id] = {0}", id);
    }

    [SkippableFact]
    public async Task ClaimRouting_Filters_Types_On_SqlServer()
    {
        RequireTestDatabase();
        using var db = new UWatchTubeDbContext(Options());
        await db.Database.MigrateAsync();
        var sf = new ServiceCollection().AddScoped(_ => new UWatchTubeDbContext(Options())).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var q = new EfJobQueue(db, NullLogger<EfJobQueue>.Instance, sf);
        var tag = Guid.NewGuid().ToString("N");
        await q.EnqueueAsync(JobType.DownloadVideo, 0, "rt-dl-" + tag, null, null, null, 3);
        await q.EnqueueAsync(JobType.RecordLiveStream, 100, "rt-live-" + tag, null, null, null, 3);
        var scanId = await q.EnqueueAsync(JobType.ScanChannel, 0, "rt-scan-" + tag, null, null, null, 3);

        using var db2 = new UWatchTubeDbContext(Options());
        var q2 = new EfJobQueue(db2, NullLogger<EfJobQueue>.Instance, sf);
        var general = await q2.ClaimNextAsync("gen", null, new[] { JobType.DownloadVideo, JobType.RecordLiveStream });
        Assert.NotNull(general);
        Assert.Equal(scanId, general!.JobId);

        using var db3 = new UWatchTubeDbContext(Options());
        var q3 = new EfJobQueue(db3, NullLogger<EfJobQueue>.Instance, sf);
        var live = await q3.ClaimNextAsync("live", new[] { JobType.RecordLiveStream }, null);
        Assert.NotNull(live);
        Assert.Equal(JobType.RecordLiveStream, live!.Type);

        await db.Database.ExecuteSqlRawAsync("DELETE FROM [JobLogs]");
        await db.Database.ExecuteSqlRawAsync("DELETE FROM [Jobs] WHERE [DedupeKey] LIKE 'rt-%-' + {0}", tag);
    }
}
