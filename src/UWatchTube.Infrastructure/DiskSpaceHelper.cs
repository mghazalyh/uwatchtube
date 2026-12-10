using System.Diagnostics;

namespace UWatchTube.Infrastructure;

/// <summary>
/// Reports free bytes for the volume actually hosting a path. On macOS, network
/// mounts (SMB/AFP under /Volumes) are incorrectly reported as the root "/" drive
/// by DriveInfo, so we resolve the real mount with `df -k` and fall back to DriveInfo.
/// </summary>
public static class DiskSpaceHelper
{
    public static long? GetAvailableBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        // df -k prints sizes in 1 KiB blocks; macOS reports 512-byte blocks with -k
        // normalized, and includes a header row with column names matching Linux.
        try
        {
            var (exit, stdout, _) = ProcessRunner.RunCapture("df", ["-k", "--", path]);
            if (exit != 0) return Fallback(path);
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2) return Fallback(path);
            var header = lines[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var availIdx = -1;
            for (var c = 0; c < header.Length; c++)
                if (header[c].StartsWith("Avail", StringComparison.OrdinalIgnoreCase)) { availIdx = c; break; }
            if (availIdx < 0) return Fallback(path);
            foreach (var line in lines.Skip(1))
            {
                var cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length <= availIdx + 1) continue;
                if (long.TryParse(cols[availIdx], out var availKiB))
                    return availKiB * 1024L;
            }
            return Fallback(path);
        }
        catch
        {
            return Fallback(path);
        }
    }

    private static long? Fallback(string path)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path)) ?? "/");
            if (drive.IsReady) return drive.AvailableFreeSpace;
        }
        catch { }
        return null;
    }
}