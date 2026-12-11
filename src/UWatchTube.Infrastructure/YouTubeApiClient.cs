using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

public sealed class YouTubeApiClient : IYouTubeApiClient
{
    private readonly HttpClient _http;
    private readonly UWatchTubeOptions _opts;
    private readonly ILogger<YouTubeApiClient> _logger;

    public YouTubeApiClient(HttpClient http, IOptions<UWatchTubeOptions> opts, ILogger<YouTubeApiClient> logger)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _opts = opts?.Value ?? throw new ArgumentNullException(nameof(opts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _http.BaseAddress = new Uri("https://www.googleapis.com/youtube/v3/");
    }

    private string ApiKey
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_opts.YouTubeApiKey))
                throw new InvalidOperationException("YouTube API key is not configured. Set UWatchTube:YouTubeApiKey, YOUTUBE_API_KEY, or UWatchTube__YouTubeApiKey.");
            return _opts.YouTubeApiKey;
        }
    }

    private async Task<T> GetWithRetryAsync<T>(string url, CancellationToken ct, int maxAttempts = 3)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    _logger.LogWarning("YouTube API transient {Status} attempt {Attempt}: {Body}", resp.StatusCode, attempt, Truncate(body, 1000));
                    last = new HttpRequestException($"Transient YouTube API status {(int)resp.StatusCode}");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
                    continue;
                }
                resp.EnsureSuccessStatusCode();
                var result = await resp.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
                if (result is null) throw new InvalidOperationException("Empty YouTube API response.");
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException ex) when (attempt < maxAttempts)
            {
                // 403/404 are permanent for this resource (e.g. comments disabled): don't waste retries.
                if (ex.Message.Contains(" 403", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains(" 404", StringComparison.OrdinalIgnoreCase))
                    throw;
                last = ex;
                _logger.LogWarning(ex, "YouTube API request failed attempt {Attempt}, retrying", attempt);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
            }
        }
        throw last ?? new HttpRequestException("YouTube API request failed.");
    }

    public async Task<(bool Attempted, string Status)> TryReportSpamAsync(string youtubeCommentId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(youtubeCommentId);
        // Write operations need OAuth (youtube.force-ssl); the app runs on an
        // API key by default, so YouTube-side action is best-effort.
        var token = Environment.GetEnvironmentVariable("YOUTUBE_OAUTH_ACCESS_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            _logger.LogInformation("Spam report skipped for comment {Comment}: no OAuth token configured", youtubeCommentId);
            return (false, "SkippedNoOAuth");
        }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"comments/markAsSpam?id={Uri.EscapeDataString(youtubeCommentId)}");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                _logger.LogInformation("Reported comment {Comment} as spam on YouTube", youtubeCommentId);
                return (true, "Applied");
            }
            _logger.LogWarning("Spam report failed for comment {Comment}: {Status} {Body}", youtubeCommentId, resp.StatusCode, Truncate(body, 500));
            return (true, $"Failed:{(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spam report errored for comment {Comment}", youtubeCommentId);
            return (true, "Failed:error");
        }
    }

    public async Task<ChannelInfo> GetChannelAsync(string channelIdOrHandleOrUrl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelIdOrHandleOrUrl);
        try
        {
            var parsed = YouTubeChannelResolver.Parse(channelIdOrHandleOrUrl);
            string url;
            if (parsed.ChannelId is not null)
                url = $"channels?part=snippet,contentDetails&id={Uri.EscapeDataString(parsed.ChannelId)}&key={ApiKey}";
            else if (parsed.Handle is not null)
                url = $"channels?part=snippet,contentDetails&forHandle={Uri.EscapeDataString(parsed.Handle)}&key={ApiKey}";
            else
                throw new ArgumentException($"Cannot resolve channel: {channelIdOrHandleOrUrl}");

            using var doc = await GetWithRetryAsync<JsonDocument>(url, ct);
            var items = doc.RootElement.GetProperty("items");
            if (items.GetArrayLength() == 0)
                throw new KeyNotFoundException($"YouTube channel not found: {channelIdOrHandleOrUrl}");
            var item = items[0];
            var id = item.GetProperty("id").GetString()!;
            var snippet = item.GetProperty("snippet");
            string? GetS(string k) => snippet.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            string? thumb = null;
            if (snippet.TryGetProperty("thumbnails", out var thumbs) && thumbs.TryGetProperty("medium", out var med) && med.TryGetProperty("url", out var u))
                thumb = u.GetString();
            string? uploads = null;
            if (item.TryGetProperty("contentDetails", out var cd) && cd.TryGetProperty("relatedPlaylists", out var rp) && rp.TryGetProperty("uploads", out var up))
                uploads = up.GetString();
            uploads ??= YouTubeChannelResolver.UploadsPlaylistIdFor(id);
            _logger.LogInformation("Resolved channel {Id} {Title}", id, GetS("title"));
            return new ChannelInfo(id, GetS("title") ?? id, parsed.Handle ?? GetS("customUrl"), GetS("description"), thumb, uploads);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "GetChannel failed for {Input}", channelIdOrHandleOrUrl);
            throw;
        }
    }

    public async Task<IReadOnlyList<PlaylistVideo>> GetRecentUploadsAsync(string uploadsPlaylistId, int maxResults, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadsPlaylistId);
        try
        {
            var all = new List<PlaylistVideo>();
            string? pageToken = null;
            int remaining = Math.Clamp(maxResults, 1, 50);
            int pages = 0;
            do
            {
                pages++;
                var url = $"playlistItems?part=snippet,contentDetails&playlistId={Uri.EscapeDataString(uploadsPlaylistId)}&maxResults={Math.Min(50, remaining)}&key={ApiKey}"
                    + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
                using var doc = await GetWithRetryAsync<JsonDocument>(url, ct);
                var root = doc.RootElement;
                if (root.TryGetProperty("items", out var items))
                {
                    foreach (var it in items.EnumerateArray())
                    {
                        var cd = it.GetProperty("contentDetails");
                        var vid = cd.TryGetProperty("videoId", out var v) ? v.GetString() : null;
                        if (string.IsNullOrWhiteSpace(vid)) continue;
                        DateTimeOffset? pub = null;
                        if (cd.TryGetProperty("videoPublishedAt", out var vp) && DateTimeOffset.TryParse(vp.GetString(), out var dto))
                            pub = dto.ToUniversalTime();
                        string? title = null;
                        if (it.TryGetProperty("snippet", out var sn) && sn.TryGetProperty("title", out var t))
                            title = t.GetString();
                        all.Add(new PlaylistVideo(vid, pub, title));
                        remaining--;
                        if (remaining <= 0) break;
                    }
                }
                pageToken = root.TryGetProperty("nextPageToken", out var nt) ? nt.GetString() : null;
                if (remaining <= 0) break;
                // Only paginate further if caller asked for more than one page; default scanner uses 10.
                if (pages >= 5) break;
            } while (pageToken is not null && remaining > 0);
            return all;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetRecentUploads failed for {Playlist}", uploadsPlaylistId);
            throw;
        }
    }

    public async Task<IReadOnlyList<YouTubeVideoDetails>> GetVideoDetailsAsync(IReadOnlyList<string> videoIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(videoIds);
        if (videoIds.Count == 0) return Array.Empty<YouTubeVideoDetails>();
        try
        {
            var result = new List<YouTubeVideoDetails>();
            foreach (var chunk in videoIds.Chunk(50))
            {
                var url = $"videos?part=snippet,contentDetails,statistics,liveStreamingDetails&id={string.Join(",", chunk.Select(Uri.EscapeDataString))}&key={ApiKey}";
                using var doc = await GetWithRetryAsync<JsonDocument>(url, ct);
                foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
                {
                    var id = it.GetProperty("id").GetString()!;
                    var sn = it.GetProperty("snippet");
                    string? S(string k) => sn.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    DateTimeOffset? pub = S("publishedAt") is string ps && DateTimeOffset.TryParse(ps, out var dto) ? dto.ToUniversalTime() : null;
                    long? L(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var n) ? n : null;
                    long? duration = null;
                    if (it.TryGetProperty("contentDetails", out var cd) && cd.TryGetProperty("duration", out var durEl))
                        duration = (long?)ParseIso8601Duration(durEl.GetString())?.TotalSeconds;
                    long? views = null, likes = null, comments = null;
                    if (it.TryGetProperty("statistics", out var st))
                    {
                        views = L(st, "viewCount"); likes = L(st, "likeCount"); comments = L(st, "commentCount");
                    }
                    string? liveStatus = S("liveBroadcastContent");
                    string? thumb = null;
                    if (sn.TryGetProperty("thumbnails", out var th) && th.TryGetProperty("medium", out var m) && m.TryGetProperty("url", out var u))
                        thumb = u.GetString();

                    // Broadcast lifecycle: scheduled/actual times decide whether a
                    // zero duration means "not aired yet" instead of "short".
                    DateTimeOffset? scheduledStart = null, actualStart = null, actualEnd = null;
                    if (it.TryGetProperty("liveStreamingDetails", out var lsd))
                    {
                        DateTimeOffset? T(string k) => lsd.TryGetProperty(k, out var v)
                            && v.ValueKind == JsonValueKind.String
                            && DateTimeOffset.TryParse(v.GetString(), out var dto)
                                ? dto.ToUniversalTime() : null;
                        scheduledStart = T("scheduledStartTime");
                        actualStart = T("actualStartTime");
                        actualEnd = T("actualEndTime");
                    }
                    // availability ("public"/"unlisted") lives under status; privacy
                    // carries private/unlisted states that must not be retried forever.
                    string? availability = null;
                    if (it.TryGetProperty("status", out var stat))
                    {
                        if (stat.TryGetProperty("privacyStatus", out var pv) && pv.ValueKind == JsonValueKind.String)
                            availability = pv.GetString();
                        if (stat.TryGetProperty("uploadStatus", out var uv) && uv.ValueKind == JsonValueKind.String
                            && uv.GetString() is "rejected" or "deleted" or "failed")
                            availability = "deleted";
                    }

                    result.Add(new YouTubeVideoDetails(id, S("title") ?? id, S("description"), pub, duration,
                        views, likes, comments, liveStatus, thumb,
                        scheduledStart, actualStart, actualEnd, availability));
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetVideoDetails failed");
            throw;
        }
    }

    internal static TimeSpan? ParseIso8601Duration(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return null;
        try { return System.Xml.XmlConvert.ToTimeSpan(iso); }
        catch { return null; }
    }

    public async Task<IReadOnlyList<YouTubeComment>> GetTopCommentsAsync(string youtubeVideoId, int maxResults, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(youtubeVideoId);
        try
        {
            // Completeness: paginate up to 500 top-level threads (10 pages of
            // 50; ~10 quota units). Callers that want a scan-time sample pass a
            // small maxResults; refresh passes 500.
            var take = Math.Clamp(maxResults, 1, 500);
            // textFormat=plainText keeps rendering simple; order=time surfaces newest discussion.
            // part=replies includes up to 5 nested replies per thread at no extra quota cost.
            // YouTube nesting is exactly 1 level: top-level threads + replies (no deeper nesting).
            var result = new List<YouTubeComment>();
            string? pageToken = null;
            int pages = 0;
            do
            {
                pages++;
                var remaining = take - result.Count;
                if (remaining <= 0) break;
                var pageSize = Math.Min(remaining, 50);
                var url = $"commentThreads?part=snippet,replies&videoId={Uri.EscapeDataString(youtubeVideoId)}&maxResults={pageSize}&order=time&textFormat=plainText&key={ApiKey}"
                    + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
                using var doc = await GetWithRetryAsync<JsonDocument>(url, ct);
                if (doc.RootElement.TryGetProperty("items", out var items))
                {
                    foreach (var it in items.EnumerateArray())
                    {
                        try
                        {
                            if (!it.TryGetProperty("snippet", out var sn)) continue;
                            if (!sn.TryGetProperty("topLevelComment", out var top)) continue;
                            var parsed = ParseCommentResource(top);
                            if (parsed is null) continue;
                            var inlineReplies = new List<YouTubeComment>();
                            int totalReplies = 0;
                            if (sn.TryGetProperty("totalReplyCount", out var trc) && trc.ValueKind == JsonValueKind.Number && trc.TryGetInt32(out var n))
                                totalReplies = Math.Max(0, n);
                            if (it.TryGetProperty("replies", out var replies) && replies.TryGetProperty("comments", out var rcomments))
                            {
                                foreach (var rc in rcomments.EnumerateArray())
                                {
                                    var r = ParseCommentResource(rc);
                                    if (r is not null) inlineReplies.Add(r);
                                }
                            }
                            result.Add(parsed with { Replies = inlineReplies, TotalReplyCount = totalReplies });
                            if (result.Count >= take) break;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Skipping malformed comment for video {Video}", youtubeVideoId);
                        }
                    }
                }
                pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var nt) ? nt.GetString() : null;
                if (string.IsNullOrWhiteSpace(pageToken)) break;
            } while (result.Count < take && pages < 10);
            // Fetch remaining replies for threads whose inline payload was truncated (inline is max 5).
            // Bounded: up to 200 replies per thread and at most 50 threads get the
            // extra fetch (~100 quota units worst case; normal videos load fully).
            int threadsLeft = 50;
            foreach (var thread in result.Where(t => t.TotalReplyCount > (t.Replies?.Count ?? 0)).ToList())
            {
                if (threadsLeft-- <= 0) break;
                try
                {
                    var missing = Math.Min(thread.TotalReplyCount - (thread.Replies?.Count ?? 0), 200);
                    var rest = await GetCommentRepliesAsync(thread.YouTubeCommentId, missing, ct);
                    var seen = new HashSet<string>((thread.Replies ?? Array.Empty<YouTubeComment>()).Select(r => r.YouTubeCommentId), StringComparer.Ordinal);
                    var merged = new List<YouTubeComment>(thread.Replies ?? Array.Empty<YouTubeComment>());
                    foreach (var r in rest)
                    {
                        if (seen.Add(r.YouTubeCommentId)) merged.Add(r);
                    }
                    result[result.IndexOf(thread)] = thread with { Replies = merged };
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Skipping reply fetch for thread {Thread}", thread.YouTubeCommentId);
                }
            }
            return result;
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("403", StringComparison.OrdinalIgnoreCase))
        {
            // Comments disabled or not accessible: not an error worth failing the scan.
            _logger.LogInformation("Comments unavailable for video {Video} (disabled or forbidden)", youtubeVideoId);
            return Array.Empty<YouTubeComment>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetTopComments failed for video {Video}", youtubeVideoId);
            throw;
        }
    }

    public async Task<IReadOnlyList<YouTubeComment>> GetCommentRepliesAsync(string topLevelYouTubeCommentId, int maxResults, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topLevelYouTubeCommentId);
        try
        {
            var take = Math.Clamp(maxResults, 1, 1000);
            var result = new List<YouTubeComment>();
            string? pageToken = null;
            int pages = 0;
            do
            {
                pages++;
                var remaining = take - result.Count;
                if (remaining <= 0) break;
                var pageSize = Math.Min(remaining, 100);
                var url = $"comments?part=snippet&parentId={Uri.EscapeDataString(topLevelYouTubeCommentId)}&maxResults={pageSize}&textFormat=plainText&key={ApiKey}"
                    + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
                using var doc = await GetWithRetryAsync<JsonDocument>(url, ct);
                if (doc.RootElement.TryGetProperty("items", out var items))
                {
                    foreach (var it in items.EnumerateArray())
                    {
                        var parsed = ParseCommentResource(it);
                        if (parsed is not null) result.Add(parsed);
                        if (result.Count >= take) break;
                    }
                }
                pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var nt) ? nt.GetString() : null;
                if (string.IsNullOrWhiteSpace(pageToken)) break;
            } while (result.Count < take && pages < 10);
            return result;
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("403", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Replies unavailable for thread {Thread} (disabled or forbidden)", topLevelYouTubeCommentId);
            return Array.Empty<YouTubeComment>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetCommentReplies failed for thread {Thread}", topLevelYouTubeCommentId);
            throw;
        }
    }

    private static YouTubeComment? ParseCommentResource(JsonElement comment)
    {
        var id = comment.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!comment.TryGetProperty("snippet", out var cs)) return null;
        string? S(string k) => cs.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        // textOriginal is raw; textDisplay is HTML-escaped even in plainText
        // mode (&amp;, &lt;). Prefer raw, decode otherwise.
        var text = S("textOriginal") ?? System.Net.WebUtility.HtmlDecode(S("textDisplay") ?? string.Empty);
        if (text.Length > 4000) text = text[..4000];
        long likes = 0;
        if (cs.TryGetProperty("likeCount", out var lc))
        {
            if (lc.ValueKind == JsonValueKind.Number && lc.TryGetInt64(out var n)) likes = n;
            else if (lc.ValueKind == JsonValueKind.String && long.TryParse(lc.GetString(), out var ns)) likes = ns;
        }
        DateTimeOffset? pub = S("publishedAt") is string ps && DateTimeOffset.TryParse(ps, out var dto) ? dto.ToUniversalTime() : null;
        string? authorChannelId = null;
        if (cs.TryGetProperty("authorChannelId", out var ac) && ac.ValueKind == JsonValueKind.Object
            && ac.TryGetProperty("value", out var acv) && acv.ValueKind == JsonValueKind.String)
            authorChannelId = acv.GetString();
        return new YouTubeComment(id, S("authorDisplayName") ?? "Unknown", text, likes, pub, null, 0, authorChannelId);
    }

    private static string Truncate(string? s, int max) => string.IsNullOrEmpty(s) ? s ?? string.Empty : (s.Length <= max ? s : s[..max]);
}
