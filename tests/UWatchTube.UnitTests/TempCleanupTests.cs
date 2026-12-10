using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Infrastructure;

namespace UWatchTube.UnitTests;

public sealed class TempCleanupTests
{
    [Fact]
    public async Task Live_Capture_Fragments_Survive_The_24h_Sweep()
    {
        var root = Path.Combine(Path.GetTempPath(), "uwt-cleanup-" + Guid.NewGuid().ToString("N"));
        var temp = Path.Combine(root, "temp");
        Directory.CreateDirectory(temp);
        try
        {
            var storage = new StorageService(
                Options.Create(new UWatchTube.Domain.UWatchTubeOptions
                {
                    MediaRoot = Path.Combine(root, "media"),
                    TempRoot = temp,
                    LogsRoot = Path.Combine(root, "logs"),
                }),
                new TestStorageHealth(),
                NullLogger<StorageService>.Instance);
            var oldOrdinary = Path.Combine(temp, "vid_abc123.mp4");
            var oldLive = Path.Combine(temp, "2iImgxq81lo_live_ec48329638f2442794e686f1e0ac112c_current.f399.mp4.part");
            var freshLive = Path.Combine(temp, "NYHsOtylMHA_live_086ab60ebf264325a4ba242ff6e93381.f299.mp4.part-Frag7520.part");
            await File.WriteAllTextAsync(oldOrdinary, "x");
            await File.WriteAllTextAsync(oldLive, "x");
            await File.WriteAllTextAsync(freshLive, "x");
            File.SetLastWriteTimeUtc(oldOrdinary, DateTime.UtcNow - TimeSpan.FromHours(25));
            File.SetLastWriteTimeUtc(oldLive, DateTime.UtcNow - TimeSpan.FromHours(25));
            File.SetLastWriteTimeUtc(freshLive, DateTime.UtcNow - TimeSpan.FromHours(1));

            await storage.CleanupOldTempFilesAsync(TimeSpan.FromHours(24));

            Assert.False(File.Exists(oldOrdinary));
            Assert.True(File.Exists(oldLive));
            Assert.True(File.Exists(freshLive));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task Ancient_Live_Fragments_Are_Eventually_Cleaned()
    {
        var root = Path.Combine(Path.GetTempPath(), "uwt-cleanup-" + Guid.NewGuid().ToString("N"));
        var temp = Path.Combine(root, "temp");
        Directory.CreateDirectory(temp);
        try
        {
            var storage = new StorageService(
                Options.Create(new UWatchTube.Domain.UWatchTubeOptions
                {
                    MediaRoot = Path.Combine(root, "media"),
                    TempRoot = temp,
                    LogsRoot = Path.Combine(root, "logs"),
                }),
                new TestStorageHealth(),
                NullLogger<StorageService>.Instance);
            var ancientLive = Path.Combine(temp, "old_live_abc.mp4.part");
            await File.WriteAllTextAsync(ancientLive, "x");
            File.SetLastWriteTimeUtc(ancientLive, DateTime.UtcNow - TimeSpan.FromDays(8));

            await storage.CleanupOldTempFilesAsync(TimeSpan.FromHours(24));

            Assert.False(File.Exists(ancientLive));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
