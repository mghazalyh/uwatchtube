using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

public sealed class YtDlpService : IYtDlpService
{
    private readonly UWatchTubeOptions _opts;
    private readonly ILogger<YtDlpService> _logger;
    private static readonly Regex ProgressRegex = new(@"(?<pct>\d{1,3}(?:\.\d+)?)%.*?of\s+(?<total>[0-9.]+\s*[KMGT]?i?B).*?at\s+(?<speed>[0-9.]+\s*[KMGT]?i?B/s).*?ETA\s+(?<eta>[0-9:]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // yt-dlp's own client selection first: it resolves formats for videos whose
    // forced clients hit the SABR-only wall (yt-dlp issue 12482, which mweb/
    // android report as "Some … formats have been skipped as they are missing a
    // URL"). Forcing "web" aborts this build with "cannot access local variable
    // 'new_player_ytcfg'", so the explicit ladder is mweb then android.
    // YouTube's JS "n" challenge must be solvable or most https formats are
    // SABR-only. yt-dlp's supported mechanism is to fetch the EJS solver bundle
    // (deno is installed as the JS runtime). Without it the availability probe
    // fails with "n challenge solving failed".
    private static readonly string[] RemoteComponents = ["--remote-components", "ejs:github"];
    private static readonly string?[] DownloadPlayerClients = [null, "mweb", "android"];
    private static readonly string?[] ProbeClientLadder = [null, "mweb,android"];
    // Subtitles are the opposite story: web/mweb now demand PO tokens for sub
    // formats (403s), while android/ios clients stay exempt. Ladder PO-exempt
    // first so caption fetches survive without any user-supplied token.
    // tv_embedded first: it sidesteps both the PO wall and the SABR format
    // skips seen on android/ios, at the cost of tripping 429s sooner under
    // burst load (retries + sleeps below absorb that).
    private static readonly string[] CaptionPlayerClients = ["tv_embedded", "android", "ios", "web"];

    public YtDlpService(IOptions<UWatchTubeOptions> opts, ILogger<YtDlpService> logger)
    {
        _opts = opts?.Value ?? throw new ArgumentNullException(nameof(opts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private string Exe => string.IsNullOrWhiteSpace(_opts.YtDlpPath) ? "yt-dlp" : _opts.YtDlpPath;

    public async Task<VideoProbeResult> ProbeAsync(string videoUrl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoUrl);
        try
        {
            var (exit, stdout, stderr) = await RunWithClientFallbackAsync(["-J", "--no-playlist", .. RemoteComponents, videoUrl], ct);
            if (exit != 0)
            {
                _logger.LogWarning("yt-dlp probe failed for {Url} exit {Exit}: {Err}", videoUrl, exit, Truncate(stderr, 2000));
                return new VideoProbeResult(false, null, null, null, false, null, null, null);
            }
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            string? Get(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var id = Get("id");
            var title = Get("title");
            string? liveStatus = Get("live_status");
            bool isLive = root.TryGetProperty("is_live", out var lv) && lv.ValueKind == JsonValueKind.True;
            var channelId = Get("channel_id");
            var channel = Get("channel") ?? Get("uploader");
            long? durationSeconds = null;
            if (root.TryGetProperty("duration", out var dv) && dv.ValueKind == JsonValueKind.Number
                && dv.TryGetDouble(out var dur) && dur > 0)
                durationSeconds = (long)Math.Round(dur);
            var availability = Get("availability");
            return new VideoProbeResult(true, id, title, liveStatus, isLive, null, channelId, channel,
                durationSeconds, availability);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Probe failed for {Url}", videoUrl);
            return new VideoProbeResult(false, null, null, null, false, null, null, null);
        }
    }

    public async Task<DownloadResult> DownloadAsync(string videoUrl, string tempFilePath, string? format, IProgress<DownloadProgress>? progress, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempFilePath);
        Exception? last = null;
        // Try each player client in order; web is frequently 403 from datacenter IPs.
        foreach (var playerClient in DownloadPlayerClients)
        {
            ct.ThrowIfCancellationRequested();
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var args = new List<string> { "--newline", "--no-playlist" };
                    args.AddRange(RemoteComponents);
                    if (playerClient is not null)
                    {
                        args.Add("--extractor-args");
                        args.Add($"youtube:player_client={playerClient}");
                    }
                    args.AddRange(new[]
                    {
                        "--retries", "3", "--fragment-retries", "3", "--retry-sleep", "2",
                        "--progress-template", "%(progress._percent_str)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.speed_str)s|%(progress.eta_str)s|%(info.id)s",
                        "-f", format ?? "bv*[ext=mp4][vcodec^=avc1]+ba[ext=m4a]/b[ext=mp4]/bv*+ba/b",
                        "--merge-output-format", "mp4",
                        "-o", tempFilePath, videoUrl
                    });
                    _logger.LogInformation("Download attempt {Url} with player client {Client} (try {Attempt})", videoUrl, playerClient ?? "default", attempt);
                    var result = await RunWithProgressAsync(args, progress, linked.Token);
                    if (result.exit == 0 && File.Exists(tempFilePath) && new FileInfo(tempFilePath).Length > 0)
                    {
                        _logger.LogInformation("Download succeeded {Url} -> {Path} ({Bytes} bytes) via {Client}", videoUrl, tempFilePath, new FileInfo(tempFilePath).Length, playerClient ?? "default");
                        return new DownloadResult(true, tempFilePath, new FileInfo(tempFilePath).Length, null, 0, null, false);
                    }
                    if (linked.Token.IsCancellationRequested || ct.IsCancellationRequested)
                        return new DownloadResult(false, null, null, null, result.exit, "Canceled", true);
                    var err = Truncate(result.stderr, 4000);
                    _logger.LogWarning("Download attempt {Url} client {Client} try {Attempt} failed exit {Exit}: {Err}", videoUrl, playerClient ?? "default", attempt, result.exit, err);
                    if (IsPermanent(err))
                        return new DownloadResult(false, null, null, null, result.exit, err, false);
                    last = new InvalidOperationException(err);
                    // 403 with web client: immediately try next client rather than sleeping.
                    if (err.Contains("403", StringComparison.OrdinalIgnoreCase) && !string.Equals(playerClient, "web", StringComparison.OrdinalIgnoreCase))
                        break;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInformation("Download canceled {Url}", videoUrl);
                    return new DownloadResult(false, null, null, null, -1, "Canceled", true);
                }
                catch (Exception ex)
                {
                    last = ex;
                    _logger.LogError(ex, "Download attempt exception for {Url} client {Client}", videoUrl, playerClient);
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
            }
        }
        return new DownloadResult(false, null, null, null, -1, last?.Message ?? "Download failed (all player clients exhausted)", false);
    }

    public async Task<(bool Available, string? Error)> CheckVodAvailableAsync(string youtubeVideoId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(youtubeVideoId);
        var url = $"https://www.youtube.com/watch?v={youtubeVideoId}";
        try
        {
            var (exit, stdout, stderr) = await RunWithClientFallbackAsync(["--skip-download", "--no-playlist",
                .. RemoteComponents, "--print", "%(id)s", url], ct);
            if (exit == 0 && !string.IsNullOrWhiteSpace(stdout))
                return (true, null);
            var err = Truncate(stderr, 1000);
            if (string.IsNullOrWhiteSpace(err)) err = $"yt-dlp exit {exit} with no playable formats";
            return (false, err);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, "transient: " + ex.Message);
        }
    }

    public async Task<VideoProbeResult> ProbeLiveAsync(string channelLiveUrl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelLiveUrl);
        try
        {
            var (exit, stdout, stderr) = await RunWithClientFallbackAsync(["-J", "--no-playlist", .. RemoteComponents, channelLiveUrl], ct);
            if (exit != 0)
            {
                _logger.LogDebug("Live probe: not live or failed for {Url}: {Err}", channelLiveUrl, Truncate(stderr, 1000));
                return new VideoProbeResult(false, null, null, "not_live", false, null, null, null);
            }
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            string? Get(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var id = Get("id");
            var title = Get("title");
            var liveStatus = Get("live_status");
            bool isLive = (root.TryGetProperty("is_live", out var lv) && lv.ValueKind == JsonValueKind.True)
                || string.Equals(liveStatus, "is_live", StringComparison.OrdinalIgnoreCase)
                || string.Equals(liveStatus, "is_upcoming", StringComparison.OrdinalIgnoreCase);
            if (!isLive || string.IsNullOrWhiteSpace(id))
                return new VideoProbeResult(false, id, title, liveStatus ?? "not_live", false, null, Get("channel_id"), Get("channel"));
            return new VideoProbeResult(true, id, title, liveStatus, true, null, Get("channel_id"), Get("channel"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live probe failed for {Url}", channelLiveUrl);
            return new VideoProbeResult(false, null, null, "error", false, null, null, null);
        }
    }

    public async Task<DownloadResult> RecordLiveAsync(string videoUrl, string tempFilePath, IProgress<DownloadProgress>? progress, Action<string>? onLiveMode = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempFilePath);
        // Preferred: DVR from-start so the whole stream (from its beginning) is
        // captured. Uses the DEFAULT player client. Forcing player_client=web makes
        // live HLS fall into the "No video formats found!" GVS PO-token wall, so a
        // pinned single client must never be used for live records. (Probe already
        // uses the working web,mweb,android ladder.)
        var fromStart = await RunLiveRecordAttemptAsync(videoUrl, tempFilePath, progress, fromStart: true, onLiveMode, ct);
        if (fromStart.Success || fromStart.Canceled || fromStart.PartialCapture)
        {
            // A partial capture short-circuits the fallback: the stream just
            // died, so a current-point retry is doomed and must not risk the
            // media we already hold.
            onLiveMode?.Invoke("FromStart");
            return fromStart with { LiveCaptureMode = "FromStart" };
        }

        // Fallback: current-point capture from the live edge onward. A fresh temp
        // path avoids merging any leftover from-start fragment parts.
        var basePath = Path.GetExtension(tempFilePath).Length > 0 ? tempFilePath[..^Path.GetExtension(tempFilePath).Length] : tempFilePath;
        var fallbackPath = $"{basePath}_current.mp4";
        DeleteLiveLeftovers(tempFilePath);
        var current = await RunLiveRecordAttemptAsync(videoUrl, fallbackPath, progress, fromStart: false, onLiveMode, ct);
        return current with { LiveCaptureMode = "CurrentPoint" };
    }

    private async Task<DownloadResult> RunLiveRecordAttemptAsync(string videoUrl, string tempFilePath, IProgress<DownloadProgress>? progress, bool fromStart, Action<string>? onLiveMode, CancellationToken ct)
    {
        var mode = fromStart ? "FromStart" : "CurrentPoint";
        var args = new List<string>
        {
            "--ignore-config", "--newline", "--no-playlist",
            "--retries", "3", "--fragment-retries", "3", "--retry-sleep", "2",
            "--merge-output-format", "mp4",
            "--progress-template", "%(progress._percent_str)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.speed_str)s|%(progress.eta_str)s|%(info.id)s",
        };
        if (fromStart) args.Add("--live-from-start");
        args.Add("-o"); args.Add(tempFilePath); args.Add(videoUrl);
        try
        {
            _logger.LogInformation("Live record attempt ({Mode}) for {Url} -> {Path}", fromStart ? "from-start" : "current-point", videoUrl, tempFilePath);
            var result = await RunWithProgressAsync(args, progress, ct, onLiveMode, mode);
            if (ct.IsCancellationRequested)
                return new DownloadResult(false, null, null, null, result.exit, "Canceled", true);
            if (result.exit == 0 && File.Exists(tempFilePath) && new FileInfo(tempFilePath).Length > 0)
                return new DownloadResult(true, tempFilePath, new FileInfo(tempFilePath).Length, null, 0, null, false);
            // The stream died mid-capture: preserve whatever was recorded for
            // downstream validation instead of failing empty-handed.
            var partial = FindPartialCapture(tempFilePath);
            if (partial is not null)
            {
                _logger.LogWarning("Live record attempt ({Mode}) interrupted; preserving partial capture {Path}", fromStart ? "from-start" : "current-point", partial);
                return new DownloadResult(false, partial, new FileInfo(partial).Length, null, result.exit, Truncate(result.stderr, 4000), false) { PartialCapture = true };
            }
            return new DownloadResult(false, null, null, null, result.exit, Truncate(result.stderr, 4000), false);
        }
        catch (OperationCanceledException)
        {
            return new DownloadResult(false, null, null, null, -1, "Canceled", true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live record attempt ({Mode}) failed for {Url}", fromStart ? "from-start" : "current-point", videoUrl);
            return new DownloadResult(false, null, null, null, -1, ex.Message, false);
        }
    }

    // Clean leftover from-start fragment/finalization parts (TempFile.f137.mp4.part, ...)
    // written alongside the output path before starting a current-point fallback.
    internal static void DeleteLiveLeftovers(string tempFilePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(tempFilePath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            var baseName = Path.GetFileName(tempFilePath);
            // Hygiene only: remove yt-dlp sidecar metadata. NEVER delete
            // anything that could be recorded media (*.part, *.mp4, fragments):
            // a partial capture is irreplaceable once the stream is gone.
            foreach (var f in Directory.GetFiles(dir, baseName + ".*"))
            {
                try
                {
                    if (!f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)) continue;
                    File.Delete(f);
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// Finds recorded media left behind by a killed/interrupted capture.
    /// Checks the target path, its .part shadow, and any format-split parts
    /// sharing the unique guid stem. Largest non-empty file wins; ffprobe
    /// (downstream) arbitrates whether it is actually playable.
    /// </summary>
    internal static string? FindPartialCapture(string tempFilePath)
    {
        try
        {
            string? best = null;
            long bestLen = 0;
            void Consider(string? path)
            {
                try
                {
                    if (path is null || !File.Exists(path)) return;
                    var len = new FileInfo(path).Length;
                    if (len > bestLen) { bestLen = len; best = path; }
                }
                catch { }
            }
            Consider(tempFilePath);
            Consider(tempFilePath + ".part");
            var dir = Path.GetDirectoryName(tempFilePath);
            var stem = Path.GetFileNameWithoutExtension(tempFilePath);
            if (!string.IsNullOrWhiteSpace(dir) && !string.IsNullOrWhiteSpace(stem) && Directory.Exists(dir))
            {
                foreach (var f in Directory.GetFiles(dir, stem + "*.part"))
                    Consider(f);
            }
            return bestLen > 0 ? best : null;
        }
        catch { return null; }
    }

    public async Task<IReadOnlyList<CaptionDownload>> DownloadCaptionsAsync(string videoUrl, string targetDir, string? language, CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(targetDir);
            var lang = string.IsNullOrWhiteSpace(language) ? "en" : language;
            // Optional user-supplied PO token (yt-dlp "client.context+TOKEN" form).
            var poToken = _opts.YoutubePoToken?.Trim();
            var poArgs = string.IsNullOrWhiteSpace(poToken)
                ? Array.Empty<string>()
                : new[] { "--extractor-args", $"youtube:po_token={poToken}" };
            foreach (var client in CaptionPlayerClients)
            {
                ct.ThrowIfCancellationRequested();
                var args = new List<string>
                {
                    "--skip-download", "--write-subs", "--write-auto-subs",
                    "--sub-langs", lang, "--sub-format", "vtt",
                    "--retries", "3", "--retry-sleep", "5", "--sleep-subtitles", "2",
                    "--extractor-args", $"youtube:player_client={client}",
                };
                args.AddRange(poArgs);
                args.AddRange(["-o", Path.Combine(targetDir, "%(id)s.%(ext)s"), "--no-playlist", videoUrl]);
                _logger.LogInformation("Caption attempt {Url} via {Client}", videoUrl, client);
                var (exit, _, stderr) = await RunAsync(args.ToArray(), ct);
                var found = CollectVtts(targetDir);
                if (found.Count > 0) return found;
                _logger.LogInformation("No {Lang} captions for {Url} via {Client} exit {Exit}: {Err}",
                    lang, videoUrl, client, exit, Truncate(stderr, 500));
                // Ease off before the next client so бурsty 429s can clear.
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            if (!lang.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                // Strict fallback: no track in the requested language — grab
                // whatever languages exist rather than giving up.
                _logger.LogInformation("No {Lang} captions for {Url}; retrying with all languages", lang, videoUrl);
                var allArgs = new List<string>
                {
                    "--skip-download", "--write-subs", "--write-auto-subs",
                    "--sub-langs", "all", "--sub-format", "vtt",
                    "--retries", "3", "--retry-sleep", "5", "--sleep-subtitles", "2",
                    "--extractor-args", $"youtube:player_client={string.Join(",", CaptionPlayerClients)}",
                };
                allArgs.AddRange(poArgs);
                allArgs.AddRange(["-o", Path.Combine(targetDir, "%(id)s.%(ext)s"), "--no-playlist", videoUrl]);
                var (exit2, _, stderr2) = await RunAsync(allArgs.ToArray(), ct);
                if (exit2 != 0)
                {
                    _logger.LogWarning("No captions at all for {Url}: {Err}", videoUrl, Truncate(stderr2, 500));
                    return Array.Empty<CaptionDownload>();
                }
                var found = CollectVtts(targetDir);
                if (found.Count == 0)
                    _logger.LogWarning("Caption run produced no VTTs for {Url}", videoUrl);
                return found;
            }
            _logger.LogWarning("No captions at all for {Url}", videoUrl);
            return Array.Empty<CaptionDownload>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Caption download failed for {Url}", videoUrl);
            return Array.Empty<CaptionDownload>();
        }
    }

    private static IReadOnlyList<CaptionDownload> CollectVtts(string targetDir)
    {
        if (!Directory.Exists(targetDir)) return Array.Empty<CaptionDownload>();
        return Directory.GetFiles(targetDir, "*.vtt")
            .Select(f => new CaptionDownload(ParseCaptionLang(f), f.Contains(".auto.", StringComparison.OrdinalIgnoreCase) ? "Automatic" : "Manual", f))
            .ToList();
    }

    /// <summary>Language from a yt-dlp subtitle filename
    /// ({id}.{lang}.vtt or {id}.{lang}.auto.vtt). YouTube ids contain no dots,
    /// so the segment after the last dot-run is the language.</summary>
    public static string ParseCaptionLang(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        if (name.EndsWith(".auto", StringComparison.OrdinalIgnoreCase))
            name = name[..^".auto".Length];
        var dot = name.LastIndexOf('.');
        // No dot: bare "{id}.vtt" with no language segment — assume English
        // (never use the video id as a language).
        if (dot < 0) return "en";
        var lang = name[(dot + 1)..];
        return string.IsNullOrWhiteSpace(lang) ? "en" : lang;
    }

    /// <summary>Runs yt-dlp with its default client selection, retrying with an
    /// explicit mweb/android ladder if the defaults fail (upstream client drift).</summary>
    private async Task<(int exit, string stdout, string stderr)> RunWithClientFallbackAsync(string[] baseArgs, CancellationToken ct)
    {
        (int exit, string stdout, string stderr) last = (1, string.Empty, "no attempt");
        foreach (var client in ProbeClientLadder)
        {
            var args = new List<string>(baseArgs);
            if (client is not null)
            {
                args.Add("--extractor-args");
                args.Add($"youtube:player_client={client}");
            }
            last = await RunAsync(args.ToArray(), ct);
            if (last.exit == 0) return last;
        }
        return last;
    }

    private async Task<(int exit, string stdout, string stderr)> RunAsync(string[] args, CancellationToken ct)
    {
        try
        {
            return await ProcessRunner.RunCaptureAsync(Exe, args, ct);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Failed to start yt-dlp ({Exe})", Exe);
            throw new InvalidOperationException($"yt-dlp not found at '{Exe}'. Install yt-dlp and configure YtDlpPath.", ex);
        }
    }

    private async Task<(int exit, string stdout, string stderr)> RunWithProgressAsync(List<string> args, IProgress<DownloadProgress>? progress, CancellationToken ct, Action<string>? onLiveMode = null, string? liveModeToReport = null)
    {
        using var proc = new Process();
        proc.StartInfo.FileName = Exe;
        foreach (var a in args) proc.StartInfo.ArgumentList.Add(a);
        ProcessRunner.ApplyStandardEnv(proc.StartInfo);
        var stderrSb = new System.Text.StringBuilder();
        var stdoutSb = new System.Text.StringBuilder();
        bool liveModeReported = false;
        void ReportLiveMode()
        {
            if (!liveModeReported && liveModeToReport is not null)
            {
                liveModeReported = true;
                onLiveMode?.Invoke(liveModeToReport);
            }
        }
        void HandleLine(string line)
        {
            if (line is null) return;
            var parsed = ParseProgressLine(line);
            if (parsed is not null)
            {
                // First progress callback confirms the mode is actually streaming.
                ReportLiveMode();
                progress?.Report(parsed);
            }
        }
        try
        {
            if (!proc.Start())
                throw new InvalidOperationException($"Failed to start {Exe}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start yt-dlp");
            throw;
        }
        // yt-dlp writes extraction logs to stdout but DOWNLOAD progress lines
        // (including --progress-template output) to stderr, so both streams must
        // feed the progress parser or heartbeats never advance mid-download.
        var stderrTask = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var line = await proc.StandardError.ReadLineAsync(ct);
                    if (line is null) break;
                    lock (stderrSb) stderrSb.AppendLine(line);
                    HandleLine(line);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
        try
        {
            while (!proc.StandardOutput.EndOfStream)
            {
                ct.ThrowIfCancellationRequested();
                var line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line is null) break;
                lock (stdoutSb) stdoutSb.AppendLine(line);
                HandleLine(line);
            }
            await proc.WaitForExitAsync(ct);
            await stderrTask;
            ReportLiveMode();
            return (proc.ExitCode, stdoutSb.ToString(), stderrSb.ToString());
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            throw;
        }
    }

    public static string FormatProgressText(DownloadProgress progress, string verb = "Downloading")
    {
        ArgumentNullException.ThrowIfNull(progress);
        var sb = new System.Text.StringBuilder($"{verb} {progress.Percent:F1}%");
        if (IsMeaningful(progress.Speed))
            sb.Append($" · {progress.Speed!.Trim()}");
        if (!string.IsNullOrWhiteSpace(progress.Eta) && !progress.Eta.Trim().Equals("NA", StringComparison.OrdinalIgnoreCase))
            sb.Append($" · ETA {progress.Eta.Trim()}");
        if (progress is { DownloadedBytes: not null })
        {
            sb.Append($" · {FormatBytes(progress.DownloadedBytes.Value)}");
            if (progress.TotalBytes is > 0) sb.Append($" / {FormatBytes(progress.TotalBytes.Value)}");
        }
        return sb.ToString();
    }

    private static bool IsMeaningful(string? value)
        => !string.IsNullOrWhiteSpace(value) && !value.Trim().Equals("NA", StringComparison.OrdinalIgnoreCase) && !value.Trim().Equals("NA/s", StringComparison.OrdinalIgnoreCase);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var v = (double)bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:F1} {units[i]}";
    }

    public static DownloadProgress? ParseProgressLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        // Machine-readable template: pct|downloaded|total|speed|eta|id
        var parts = line.Split('|');
        if (parts.Length >= 5)
        {
            try
            {
                var pctStr = parts[0].Trim().TrimEnd('%', ' ');
                // Live --live-from-start downloads video+audio concurrently and
                // yt-dlp prefixes each progress-template line with its file index
                // (e.g. "2:   0.0%|1024|NA|NA|NA|jhoe1acwk0E"), which would make
                // the percent unparseable. Strip a leading "<n>:" before parsing.
                var idx = System.Text.RegularExpressions.Regex.Match(pctStr, @"^\d+:\s*(.+)$");
                if (idx.Success) pctStr = idx.Groups[1].Value;
                if (double.TryParse(pctStr.TrimEnd('%'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var pct))
                {
                    long? dl = long.TryParse(parts[1].Trim(), out var d) ? d : null;
                    long? tot = (parts[2].Trim().Equals("NA", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(parts[2])) ? null : (long.TryParse(parts[2].Trim(), out var t) ? t : null);
                    return new DownloadProgress(Math.Clamp(pct, 0, 100), dl, tot, parts[3].Trim(), parts[4].Trim(), parts.Length > 5 ? parts[5].Trim() : null);
                }
            }
            catch { }
        }
        var m = ProgressRegex.Match(line);
        if (m.Success && double.TryParse(m.Groups["pct"].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var p2))
            return new DownloadProgress(Math.Clamp(p2, 0, 100), null, null, m.Groups["speed"].Value, m.Groups["eta"].Value, null);
        return null;
    }

    public static bool IsPermanent(string error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        var e = error.ToLowerInvariant();
        return e.Contains("private video") || e.Contains("video unavailable") || e.Contains("has been removed")
            || e.Contains("members-only") || e.Contains("members only") || e.Contains("join this channel")
            || e.Contains("confirm your age") || e.Contains("age-restricted") || e.Contains("age restricted")
            || e.Contains("urlopen error") && e.Contains("404") || e.Contains("unsupported url");
    }

    private static string Truncate(string? s, int max) => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[^max..]);
}

public sealed class FfmpegService : IFfmpegService
{
    private readonly UWatchTubeOptions _opts;
    private readonly ILogger<FfmpegService> _logger;

    public FfmpegService(IOptions<UWatchTubeOptions> opts, ILogger<FfmpegService> logger)
    {
        _opts = opts?.Value ?? throw new ArgumentNullException(nameof(opts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return new MediaProbeResult(false, null, null, null, null, null, null, null, "Path required");
        try
        {
            if (!File.Exists(filePath))
                return new MediaProbeResult(false, null, null, null, null, null, null, null, "File not found");
            var exe = string.IsNullOrWhiteSpace(_opts.FfprobePath) ? "ffprobe" : _opts.FfprobePath;
            int exit;
            string stdout, stderr;
            try
            {
                (exit, stdout, stderr) = await ProcessRunner.RunCaptureAsync(exe,
                    ["-v", "quiet", "-print_format", "json", "-show_format", "-show_streams", filePath], ct);
            }
            catch (InvalidOperationException)
            {
                return new MediaProbeResult(false, null, null, null, null, null, null, null, "Failed to start ffprobe");
            }
            if (exit != 0)
            {
                _logger.LogWarning("ffprobe failed for {Path} exit {Exit}: {Err}", filePath, exit, stderr);
                return new MediaProbeResult(false, null, null, null, null, null, null, null, stderr.Trim());
            }
            using var doc = JsonDocument.Parse(stdout);
            string? vcodec = null, acodec = null;
            int? w = null, h = null;
            double? dur = null;
            if (doc.RootElement.TryGetProperty("streams", out var streams))
            {
                foreach (var s in streams.EnumerateArray())
                {
                    var ctype = s.TryGetProperty("codec_type", out var ct2) ? ct2.GetString() : null;
                    var cname = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null;
                    if (ctype == "video" && vcodec is null)
                    {
                        vcodec = cname;
                        if (s.TryGetProperty("width", out var ww) && ww.TryGetInt32(out var wi)) w = wi;
                        if (s.TryGetProperty("height", out var hh) && hh.TryGetInt32(out var hi)) h = hi;
                    }
                    if (ctype == "audio" && acodec is null) acodec = cname;
                }
            }
            if (doc.RootElement.TryGetProperty("format", out var fmt))
            {
                if (fmt.TryGetProperty("duration", out var d) && double.TryParse(d.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var dd))
                    dur = dd;
            }
            var size = new FileInfo(filePath).Length;
            return new MediaProbeResult(true, vcodec, acodec, "mp4", w, h, dur, size, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ffprobe exception for {Path}", filePath);
            return new MediaProbeResult(false, null, null, null, null, null, null, null, ex.Message);
        }
    }

    public async Task<TranscodeResult> EnsurePlaybackCompatibleAsync(string inputPath, string outputPath, CancellationToken ct = default)
    {
        try
        {
            var probe = await ProbeAsync(inputPath, ct);
            if (!probe.Success)
                return new TranscodeResult(false, null, probe.Error);
            var info = new MediaProbeInfo { VideoCodec = probe.VideoCodec, AudioCodec = probe.AudioCodec, Container = probe.Container, Width = probe.Width, Height = probe.Height };
            if (!MediaCompatibility.NeedsTranscode(info))
            {
                if (!string.Equals(inputPath, outputPath, StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(inputPath, outputPath, true);
                }
                return new TranscodeResult(true, outputPath, null);
            }
            var exe = string.IsNullOrWhiteSpace(_opts.FfmpegPath) ? "ffmpeg" : _opts.FfmpegPath;
            int exit;
            string stderr;
            try
            {
                (exit, _, stderr) = await ProcessRunner.RunCaptureAsync(exe,
                    ["-y", "-i", inputPath, "-c:v", "libx264", "-preset", "veryfast",
                     "-c:a", "aac", "-movflags", "+faststart", outputPath], ct);
            }
            catch (InvalidOperationException)
            {
                return new TranscodeResult(false, null, "Failed to start ffmpeg");
            }
            if (exit != 0)
            {
                _logger.LogError("ffmpeg transcode failed exit {Exit}: {Err}", exit, stderr);
                return new TranscodeResult(false, null, stderr.Length > 2000 ? stderr[^2000..] : stderr);
            }
            _logger.LogInformation("Transcoded {In} -> {Out}", inputPath, outputPath);
            return new TranscodeResult(true, outputPath, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Transcode exception");
            return new TranscodeResult(false, null, ex.Message);
        }
    }

    /// <summary>True when the moov atom precedes mdat (browser can start
    /// playback immediately). Scans top-level atoms from the head; resolves
    /// in the first kilobytes for normal files.</summary>
    public static bool IsFastStart(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, false);
            const long scanCap = 512L * 1024 * 1024;
            var header = new byte[8];
            while (fs.Position < Math.Min(fs.Length, scanCap))
            {
                if (fs.Read(header, 0, 8) < 8) return false;
                uint size = ((uint)header[0] << 24) | ((uint)header[1] << 16) | ((uint)header[2] << 8) | header[3];
                var type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
                if (type == "moov") return true;
                if (type == "mdat") return false;
                long advance;
                if (size == 1)
                {
                    var large = new byte[8];
                    if (fs.Read(large, 0, 8) < 8) return false;
                    long ls = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt64(large, 0));
                    advance = ls - 16;
                }
                else if (size == 0) return false;
                else advance = size - 8;
                if (advance <= 0) return false;
                fs.Seek(advance, SeekOrigin.Current);
            }
            return false;
        }
        catch { return false; }
    }

    public async Task<TranscodeResult> RemuxFaststartAsync(string inputPath, string outputPath, CancellationToken ct = default)
    {
        try
        {
            var exe = string.IsNullOrWhiteSpace(_opts.FfmpegPath) ? "ffmpeg" : _opts.FfmpegPath;
            int exit;
            string stderr;
            try
            {
                (exit, _, stderr) = await ProcessRunner.RunCaptureAsync(exe,
                    ["-y", "-i", inputPath, "-c", "copy", "-movflags", "+faststart", outputPath], ct);
            }
            catch (InvalidOperationException)
            {
                return new TranscodeResult(false, null, "Failed to start ffmpeg");
            }
            if (exit != 0)
            {
                _logger.LogWarning("Faststart remux failed exit {Exit}: {Err}", exit, stderr);
                return new TranscodeResult(false, null, stderr.Length > 2000 ? stderr[^2000..] : stderr);
            }
            _logger.LogInformation("Faststart remux {In} -> {Out}", inputPath, outputPath);
            return new TranscodeResult(true, outputPath, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Faststart remux exception");
            return new TranscodeResult(false, null, ex.Message);
        }
    }
}
