using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure.Reco;

/// <summary>Thrown for expected Reco failures; controllers map Code/Status to
/// the API error envelope. Messages are safe for clients.</summary>
public sealed class RecoException : Exception
{
    public string Code { get; }
    public int Status { get; }
    public object? Extra { get; }
    public RecoException(string code, string message, int status = 400, object? extra = null)
        : base(message)
    {
        Code = code;
        Status = status;
        Extra = extra;
    }
}

public sealed record RecoAccountConfig(string ApiKey, string ClientVersion, string? VisitorData);

/// <summary>Authenticated WEB-client YouTube homepage reader. Uses the same
/// cookies as watched-sync; never logs or returns cookie material.</summary>
public sealed class RecoYouTubeClient
{
    private const string UserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        AllowAutoRedirect = true,
    })
    { Timeout = TimeSpan.FromSeconds(25) };

    private readonly ISettingsService _settings;
    private readonly ILogger<RecoYouTubeClient> _logger;
    private static RecoAccountConfig? _config;
    private static DateTimeOffset _configAt = DateTimeOffset.MinValue;
    private static readonly SemaphoreSlim ConfigGate = new(1, 1);

    public RecoYouTubeClient(ISettingsService settings, ILogger<RecoYouTubeClient> logger)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static string ResolvePath(string configured) =>
        Path.IsPathRooted(configured) ? configured : Path.Combine(AppContext.BaseDirectory, configured);

    public async Task<bool> CookiesPresentAsync(CancellationToken ct)
    {
        try
        {
            var opts = await _settings.GetAsync(ct);
            var p = ResolvePath(opts.YouTubeCookiesFile);
            return File.Exists(p) && new FileInfo(p).Length > 0;
        }
        catch { return false; }
    }

    /// <summary>Netscape cookies.txt → Cookie header (youtube.com only).
    /// Handles #HttpOnly_ prefixes and TRUE/FALSE flags. Values never logged.</summary>
    internal static string BuildCookieHeader(string path)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.TrimEnd('\r', '\n');
            if (line.Length == 0) continue;
            if (line[0] == '#' && !line.StartsWith("#HttpOnly_", StringComparison.Ordinal)) continue;
            var cols = line.Split('\t');
            if (cols.Length < 7) continue;
            var domain = cols[0].Replace("#HttpOnly_", string.Empty, StringComparison.Ordinal);
            if (!domain.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)) continue;
            var name = cols[5];
            if (!seen.Add(name)) continue;
            parts.Add($"{name}={cols[6]}");
        }
        return string.Join("; ", parts);
    }

    private async Task<RecoAccountConfig> GetConfigAsync(string cookieHeader, CancellationToken ct)
    {
        if (_config is not null && DateTimeOffset.UtcNow - _configAt < TimeSpan.FromMinutes(30))
            return _config;
        await ConfigGate.WaitAsync(ct);
        try
        {
            if (_config is not null && DateTimeOffset.UtcNow - _configAt < TimeSpan.FromMinutes(30))
                return _config;
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                throw new RecoException("youtube_unreachable", $"YouTube homepage HTTP {(int)resp.StatusCode}.", 502);
            var html = await resp.Content.ReadAsStringAsync(ct);
            var key = Extract(html, "INNERTUBE_API_KEY");
            var ver = Extract(html, "INNERTUBE_CLIENT_VERSION");
            var vis = Extract(html, "VISITOR_DATA");
            if (key is null || ver is null)
                throw new RecoException("feed_parse_changed", "Could not read YouTube client configuration.", 502);
            _config = new RecoAccountConfig(key, ver, vis);
            _configAt = DateTimeOffset.UtcNow;
            return _config;
        }
        finally { ConfigGate.Release(); }
    }

    private static string? Extract(string html, string name)
    {
        var marker = "\"" + name + "\":\"";
        var i = html.IndexOf(marker, StringComparison.Ordinal);
        if (i < 0) return null;
        i += marker.Length;
        var end = html.IndexOf('"', i);
        return end > i ? html[i..end] : null;
    }

    public async Task<(List<RecoCandidate> Candidates, bool Authenticated)> GetHomeCandidatesAsync(CancellationToken ct)
    {
        var opts = await _settings.GetAsync(ct);
        var cookiesPath = ResolvePath(opts.YouTubeCookiesFile);
        if (!File.Exists(cookiesPath))
            throw new RecoException("cookies_missing",
                "YouTube cookies are not configured on the server.", 503);
        string cookieHeader;
        try { cookieHeader = BuildCookieHeader(cookiesPath); }
        catch
        {
            throw new RecoException("cookies_invalid", "YouTube cookies file could not be read.", 503);
        }
        if (string.IsNullOrWhiteSpace(cookieHeader))
            throw new RecoException("cookies_invalid", "YouTube cookies file has no YouTube cookies.", 503);

        var cfg = await GetConfigAsync(cookieHeader, ct);
        var pages = Math.Clamp(opts.RecoFeedPages, 1, 5);
        var all = new List<RecoCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? continuation = null;
        for (int page = 1; page <= pages; page++)
        {
            object body = continuation is null
                ? new
                {
                    context = new
                    {
                        client = new
                        {
                            clientName = "WEB",
                            clientVersion = cfg.ClientVersion,
                            hl = "en",
                            gl = "US",
                            visitorData = cfg.VisitorData ?? string.Empty,
                        }
                    },
                    browseId = "FEwhat_to_watch",
                }
                : new
                {
                    context = new
                    {
                        client = new
                        {
                            clientName = "WEB",
                            clientVersion = cfg.ClientVersion,
                            hl = "en",
                            gl = "US",
                            visitorData = cfg.VisitorData ?? string.Empty,
                        }
                    },
                    continuation,
                };

            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"https://www.youtube.com/youtubei/v1/browse?prettyPrint=false&key={cfg.ApiKey}")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            req.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.youtube.com/");
            req.Headers.TryAddWithoutValidation("X-Youtube-Client-Name", "1");
            req.Headers.TryAddWithoutValidation("X-Youtube-Client-Version", cfg.ClientVersion);

            using var resp = await Http.SendAsync(req, ct);
            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new RecoException("youtube_auth_failed",
                    "YouTube rejected the saved session. Sign in again and re-export cookies.", 502);
            if (!resp.IsSuccessStatusCode)
            {
                // Page 1 failure is fatal; later pages just stop the walk.
                if (page == 1)
                    throw new RecoException("youtube_unreachable", $"YouTube browse HTTP {(int)resp.StatusCode}.", 502);
                break;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            int added = 0;
            string? next = null;
            try
            {
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                foreach (var c in RecoFeedParser.Parse(doc))
                {
                    if (seen.Add(c.YouTubeVideoId)) { all.Add(c); added++; }
                }
                next = RecoFeedParser.FindContinuationToken(doc.RootElement);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Reco homepage page {Page} was not valid JSON", page);
                if (page == 1)
                    throw new RecoException("feed_parse_changed",
                        "YouTube returned an unreadable homepage payload.", 502);
                break;
            }
            _logger.LogInformation("Reco homepage page {Page}: +{Added} candidates (total {Total})",
                page, added, all.Count);
            if (next is null || added == 0) break;
            continuation = next;
            await Task.Delay(250, ct);
        }
        return (all, true);
    }
}
