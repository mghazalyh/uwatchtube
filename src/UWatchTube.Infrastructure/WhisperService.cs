using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

/// <summary>Local transcription via whisper.cpp (Metal on Apple Silicon):
/// the permanent-immunity path when YouTube walls off subtitles entirely.
/// At most 2 concurrent transcriptions so media serving never starves.</summary>
public sealed class WhisperService : IWhisperService
{
    private readonly UWatchTubeOptions _opts;
    private readonly ILogger<WhisperService> _logger;
    private static readonly SemaphoreSlim Gate = new(2);
    private const string DefaultModelUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin";

    public WhisperService(IOptions<UWatchTubeOptions> opts, ILogger<WhisperService> logger)
    {
        _opts = opts?.Value ?? throw new ArgumentNullException(nameof(opts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<string?> TranscribeToVttAsync(string mediaFileAbs, string outputDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaFileAbs) || !File.Exists(mediaFileAbs))
            return null;
        var exe = string.IsNullOrWhiteSpace(_opts.WhisperPath) ? "whisper-cli" : _opts.WhisperPath;
        var model = ResolvePath(_opts.WhisperModelPath);
        if (!File.Exists(model))
        {
            _logger.LogInformation("Whisper model missing at {Model}; downloading base.en (~150MB) once", model);
            if (!await TryDownloadModelAsync(model, ct)) return null;
        }
        await Gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(outputDir);
            var tag = Guid.NewGuid().ToString("N");
            var wav = Path.Combine(outputDir, $"whisper-{tag}.wav");
            try
            {
                var ffmpeg = string.IsNullOrWhiteSpace(_opts.FfmpegPath) ? "ffmpeg" : _opts.FfmpegPath;
                var (fexit, _, fstderr) = await ProcessRunner.RunCaptureAsync(ffmpeg,
                    ["-y", "-i", mediaFileAbs, "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", wav], ct);
                if (fexit != 0 || !File.Exists(wav))
                {
                    _logger.LogWarning("Whisper audio extract failed for {Media}: {Err}", mediaFileAbs, Truncate(fstderr, 500));
                    return null;
                }
                var prefix = Path.Combine(outputDir, $"whisper-{tag}");
                var sw = Stopwatch.StartNew();
                var (wexit, _, wstderr) = await ProcessRunner.RunCaptureAsync(exe,
                    ["-m", model, "-f", wav, "-l", "en", "-t", "4", "-ovtt", "-of", prefix], ct);
                sw.Stop();
                var vtt = prefix + ".vtt";
                if (wexit != 0 || !File.Exists(vtt) || new FileInfo(vtt).Length < 100)
                {
                    _logger.LogWarning("Whisper transcription failed for {Media} exit {Exit} in {Secs}s: {Err}",
                        mediaFileAbs, wexit, (int)sw.Elapsed.TotalSeconds, Truncate(wstderr, 500));
                    return null;
                }
                _logger.LogInformation("Whisper transcribed {Media} in {Secs}s ({Bytes} bytes VTT)",
                    mediaFileAbs, (int)sw.Elapsed.TotalSeconds, new FileInfo(vtt).Length);
                return vtt;
            }
            finally
            {
                try { if (File.Exists(wav)) File.Delete(wav); } catch { }
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string ResolvePath(string p) =>
        Path.IsPathRooted(p) ? p : Path.Combine(AppContext.BaseDirectory, p);

    private async Task<bool> TryDownloadModelAsync(string modelPath, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);
            var tmp = modelPath + ".part";
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            using var resp = await http.GetAsync(DefaultModelUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(tmp);
            await (await resp.Content.ReadAsStreamAsync(ct)).CopyToAsync(fs, ct);
            File.Move(tmp, modelPath, true);
            _logger.LogInformation("Whisper model downloaded ({Bytes} bytes)", new FileInfo(modelPath).Length);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Whisper model download failed");
            return false;
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[^max..]);
}
