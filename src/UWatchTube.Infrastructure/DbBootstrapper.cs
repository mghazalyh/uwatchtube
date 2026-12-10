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
}
