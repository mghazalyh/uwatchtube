using System.Diagnostics;

namespace UWatchTube.Infrastructure;

/// <summary>Single shared layer for launching child processes (items 20/22):
/// no shell ever (args via ArgumentList only), an explicit documented
/// environment (UTF-8 locale, known tool PATH), streams always captured.
/// Replaces the ad-hoc Process blocks previously scattered across services.</summary>
public static class ProcessRunner
{
    /// <summary>Explicit environment for every child process. Inherits the
    /// server process environment, then pins the values child tools depend
    /// on: UTF-8 I/O and a PATH that includes the usual macOS tool locations
    /// (Homebrew, /usr/local) so yt-dlp/ffmpeg/ffprobe resolve identically
    /// under launchd, Docker, and interactive shells.</summary>
    public static void ApplyStandardEnv(ProcessStartInfo psi)
    {
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.Environment["LC_ALL"] = "C.UTF-8";
        psi.Environment["LANG"] = "C.UTF-8";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        var path = psi.Environment.TryGetValue("PATH", out var p) ? p ?? string.Empty : string.Empty;
        foreach (var dir in new[] { "/opt/homebrew/bin", "/usr/local/bin" })
        {
            if (!path.Split(Path.PathSeparator).Contains(dir, StringComparer.Ordinal))
                path = string.IsNullOrEmpty(path) ? dir : path + Path.PathSeparator + dir;
        }
        psi.Environment["PATH"] = path;
    }

    public static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe);
        foreach (var a in args) psi.ArgumentList.Add(a);
        ApplyStandardEnv(psi);
        return psi;
    }

    /// <summary>Run to completion, capturing both streams. Throws only when
    /// the process cannot be started; non-zero exits are returned, not thrown.</summary>
    public static async Task<(int exit, string stdout, string stderr)> RunCaptureAsync(
        string exe, IEnumerable<string> args, CancellationToken ct = default)
    {
        using var proc = new Process { StartInfo = StartInfo(exe, args) };
        if (!proc.Start())
            throw new InvalidOperationException($"Failed to start '{exe}'.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    /// <summary>Synchronous variant for call sites that cannot go async (df).</summary>
    public static (int exit, string stdout, string stderr) RunCapture(
        string exe, IEnumerable<string> args)
    {
        using var proc = new Process { StartInfo = StartInfo(exe, args) };
        if (!proc.Start())
            throw new InvalidOperationException($"Failed to start '{exe}'.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }
}
