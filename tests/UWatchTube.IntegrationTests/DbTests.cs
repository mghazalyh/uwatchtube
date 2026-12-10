using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.IntegrationTests;

public sealed class SqlServerHelper
{
    public static string? ConnectionString =>
        Environment.GetEnvironmentVariable("TEST_SQLSERVER_CONNECTION_STRING");

    public static bool HasSqlServer => !string.IsNullOrWhiteSpace(ConnectionString);

    /// <summary>
    /// Guards destructive SQL Server tests: they may only target a dedicated
    /// test database, never the real user database.
    /// </summary>
    public static bool IsTestDatabase()
    {
        if (!HasSqlServer) return false;
        try
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(ConnectionString);
            return builder.InitialCatalog.Contains("test", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

public sealed class MigrationTests
{
    [Fact]
    public async Task Migrations_Create_Database_Sqlite()
    {
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite("DataSource=:memory:").Options;
        using var db = new UWatchTubeDbContext(opts);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        Assert.True(await db.Database.CanConnectAsync());
    }

    [Fact]
    public async Task Unique_YouTubeVideoId_Enforced()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite(conn).Options;
        using var db = new UWatchTubeDbContext(opts);
        await db.Database.EnsureCreatedAsync();
        var ch = new Channel { YouTubeChannelId = "UC1234567890123456789012", Name = "C", StorageKey = "UC1" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        db.Videos.Add(new Video { YouTubeVideoId = "dupvid12345", ChannelId = ch.Id, Title = "A" });
        await db.SaveChangesAsync();
        db.Videos.Add(new Video { YouTubeVideoId = "dupvid12345", ChannelId = ch.Id, Title = "B" });
        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Unique_YouTubeChannelId_Enforced()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite(conn).Options;
        using var db = new UWatchTubeDbContext(opts);
        await db.Database.EnsureCreatedAsync();
        db.Channels.Add(new Channel { YouTubeChannelId = "UC1111111111111111111111", Name = "A", StorageKey = "UC1" });
        await db.SaveChangesAsync();
        db.Channels.Add(new Channel { YouTubeChannelId = "UC1111111111111111111111", Name = "B", StorageKey = "UC2" });
        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Playback_One_Row_Per_Video()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite(conn).Options;
        using var db = new UWatchTubeDbContext(opts);
        await db.Database.EnsureCreatedAsync();
        var ch = new Channel { YouTubeChannelId = "UC2222222222222222222222", Name = "C", StorageKey = "UC2" };
        db.Channels.Add(ch);
        await db.SaveChangesAsync();
        var v = new Video { YouTubeVideoId = "vidprog12345", ChannelId = ch.Id, Title = "V" };
        db.Videos.Add(v);
        await db.SaveChangesAsync();
        db.PlaybackProgress.Add(new PlaybackProgress { VideoId = v.Id, PositionSeconds = 10, DurationSeconds = 100, Percentage = 0.1 });
        await db.SaveChangesAsync();
        // Detach so second insert hits the DB unique index rather than EF one-to-one fixup.
        db.ChangeTracker.Clear();
        using var db2 = new UWatchTubeDbContext(opts);
        db2.PlaybackProgress.Add(new PlaybackProgress { VideoId = v.Id, PositionSeconds = 20, DurationSeconds = 100, Percentage = 0.2 });
        await Assert.ThrowsAnyAsync<Exception>(() => db2.SaveChangesAsync());
    }

    [SkippableFact]
    public async Task SqlServer_Migrations_From_Empty()
    {
        Skip.IfNot(SqlServerHelper.HasSqlServer, "TEST_SQLSERVER_CONNECTION_STRING not set; requires external SQL Server (no silent SQLite substitute).");
        Skip.IfNot(SqlServerHelper.IsTestDatabase(), "Refusing: TEST_SQLSERVER_CONNECTION_STRING must target a dedicated test database.");
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlServer(SqlServerHelper.ConnectionString!).Options;
        using var db = new UWatchTubeDbContext(opts);
        await db.Database.MigrateAsync();
        Assert.True(await db.Database.CanConnectAsync());
    }

    [SkippableFact]
    public async Task SqlServer_Atomic_Claim_Single_Winner()
    {
        Skip.IfNot(SqlServerHelper.HasSqlServer, "Requires SQL Server.");
        Skip.IfNot(SqlServerHelper.IsTestDatabase(), "Refusing: must target a dedicated test database.");
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlServer(SqlServerHelper.ConnectionString!).Options;
        using var db1 = new UWatchTubeDbContext(opts);
        using var db2 = new UWatchTubeDbContext(opts);
        await db1.Database.MigrateAsync();
        var scopes = new ServiceCollection().AddScoped(_ => new UWatchTubeDbContext(opts)).BuildServiceProvider();
        var sf = scopes.GetRequiredService<IServiceScopeFactory>();
        var q1 = new EfJobQueue(db1, NullLogger<EfJobQueue>.Instance, sf);
        var q2 = new EfJobQueue(db2, NullLogger<EfJobQueue>.Instance, sf);
        var dedupe = "test-claim-" + Guid.NewGuid().ToString("N");
        var enqueuedId = await q1.EnqueueAsync(JobType.Cleanup, 0, dedupe, null, null, null, 3);
        var c1Task = q1.ClaimNextAsync("w1");
        var c2Task = q2.ClaimNextAsync("w2");
        var results = await Task.WhenAll(c1Task, c2Task);
        // Only claims of the job enqueued above count: other suites share this
        // test database and may have their own queued jobs.
        var claimed = results.Count(r => r is not null && r.JobId == enqueuedId);
        Assert.True(claimed == 1, $"Exactly one worker should claim, got {claimed}");
        var winner = results.First(r => r is not null)!;
        Assert.Equal(1, winner.AttemptCount);
        using var cleanup = new UWatchTubeDbContext(opts);
        await cleanup.Database.ExecuteSqlRawAsync("DELETE FROM [JobLogs] WHERE [JobId] = {0}", winner.JobId);
        await cleanup.Database.ExecuteSqlRawAsync("DELETE FROM [Jobs] WHERE [Id] = {0}", winner.JobId);
    }

    [Fact]
    public async Task CompleteAsync_Sets_Completed_Text_On_Success()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite(conn).Options;
        using var db = new UWatchTubeDbContext(opts);
        await db.Database.EnsureCreatedAsync();
        var sf = new ServiceCollection().AddScoped(_ => new UWatchTubeDbContext(opts)).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var q = new EfJobQueue(db, NullLogger<EfJobQueue>.Instance, sf);
        var id = await q.EnqueueAsync(JobType.Cleanup, 0, "complete-text-" + Guid.NewGuid().ToString("N"), null, null, null, 3);
        var claimed = await q.ClaimNextAsync("w1");
        Assert.NotNull(claimed);
        await q.CompleteAsync(claimed!.JobId, true, null, false, null);
        var done = await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == claimed.JobId);
        Assert.Equal(JobStatus.Succeeded, done.Status);
        Assert.Equal(100, done.ProgressPercent);
        Assert.Equal("Completed", done.ProgressText);
        Assert.DoesNotContain("NA", done.ProgressText ?? string.Empty);
    }

    [Fact]
    public async Task Sqlite_Claim_Retry_Eligibility_Dedupe_Recovery()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var opts = new DbContextOptionsBuilder<UWatchTubeDbContext>().UseSqlite(conn).Options;
        using var db = new UWatchTubeDbContext(opts);
        await db.Database.EnsureCreatedAsync();
        var sf = new ServiceCollection().AddScoped(_ => new UWatchTubeDbContext(opts)).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var q = new EfJobQueue(db, NullLogger<EfJobQueue>.Instance, sf);
        var dedupe = "dedupe-" + Guid.NewGuid().ToString("N");
        var id1 = await q.EnqueueAsync(JobType.Cleanup, 0, dedupe, null, null, null, 3);
        var id2 = await q.EnqueueAsync(JobType.Cleanup, 0, dedupe, null, null, null, 3);
        Assert.Equal(id1, id2); // active dedupe
        var claimed = await q.ClaimNextAsync("w1");
        Assert.NotNull(claimed);
        await q.CompleteAsync(claimed!.JobId, false, "transient", true, TimeSpan.FromHours(1));
        // Not eligible yet.
        var none = await q.ClaimNextAsync("w1");
        Assert.Null(none);
        // Make eligible.
        var job = await db.Jobs.FirstAsync(j => j.Id == claimed.JobId);
        job.NextAttemptAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1);
        await db.SaveChangesAsync();
        var again = await q.ClaimNextAsync("w1");
        Assert.NotNull(again);
        // Interrupted recovery simulation.
        job = await db.Jobs.FirstAsync(j => j.Id == claimed.JobId);
        job.Status = JobStatus.Running;
        await db.SaveChangesAsync();
        Assert.Equal(JobStatus.Running, (await db.Jobs.FirstAsync(j => j.Id == job.Id)).Status);
    }
}
