using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Options;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<UWatchTubeDbContext>
{
    public UWatchTubeDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<UWatchTubeDbContext>()
            .UseSqlServer("Server=(localdb)\\mssqllocaldb;Database=UWatchTube;Trusted_Connection=True;TrustServerCertificate=True")
            .Options;
        return new UWatchTubeDbContext(options);
    }
}

public static class DbBootstrapper
{
    public static async Task MigrateAsync(UWatchTubeDbContext db, UWatchTubeOptions opts, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(opts);
        try
        {
            // Branch on the ACTUAL database provider behind this context, not the
            // configured default: test harnesses legitimately swap the context
            // (e.g. Testing uses isolated SQLite) while config still names SQL Server.
            if (db.Database.IsSqlServer())
            {
                await db.Database.MigrateAsync(ct);
            }
            else
            {
                await db.Database.EnsureCreatedAsync(ct);
                // EnsureCreated never alters an existing schema, and this install
                // has no EF migration history (the database was created by
                // EnsureCreated when the app moved to SQLite). Evolve additively.
                await EnsureSqliteSchemaAsync(db, ct);
            }
            if (!await db.Settings.AnyAsync(ct))
            {
                db.Settings.Add(new ApplicationSetting { Key = "__initialized", Value = DateTimeOffset.UtcNow.ToString("o") });
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Database migration attempt failed");
            throw;
        }
    }

    private static async Task EnsureSqliteSchemaAsync(UWatchTubeDbContext db, CancellationToken ct)
    {
        var columns = new (string Table, string Column, string Ddl)[]
        {
            ("Videos", "ScheduledStartAtUtc", "TEXT NULL"),
            ("Videos", "Availability", "TEXT NULL"),
            ("Videos", "MetadataRefreshedAtUtc", "TEXT NULL"),
            ("Videos", "NextMetadataRefreshAtUtc", "TEXT NULL"),
            ("Videos", "MetadataRefreshAttempts", "INTEGER NOT NULL DEFAULT 0"),
        };
        foreach (var (table, column, ddl) in columns)
        {
            if (await ColumnExistsAsync(db, table, column, ct)) continue;
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {ddl};", ct);
            Serilog.Log.Information("SQLITE_SCHEMA_ADDED table={Table} column={Column}", table, column);
        }
        await db.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_Videos_NextMetadataRefreshAtUtc\" ON \"Videos\" (\"NextMetadataRefreshAtUtc\");", ct);
    }

    private static async Task<bool> ColumnExistsAsync(UWatchTubeDbContext db, string table, string column, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        var wasClosed = conn.State != System.Data.ConnectionState.Open;
        if (wasClosed) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        finally
        {
            if (wasClosed) await conn.CloseAsync();
        }
    }
}
