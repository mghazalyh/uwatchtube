using System.Text.Json;

namespace UWatchTube.Infrastructure.Reco;

/// <summary>One recommendation extracted from the authenticated YouTube
/// homepage. Order of <c>Candidates</c> is encounter order (diagnostics only —
/// the feed is re-sorted by publication time later).</summary>
public sealed record RecoCandidate(
    string YouTubeVideoId,
    string? Title,
    string? ChannelTitle,
    string? ChannelId,
    string? DurationText,
    string? ViewText);

/// <summary>Pure homepage payload parser (unit-tested, no I/O). Supports the
/// current WEB renderer (lockupViewModel, contentType VIDEO) plus legacy
/// videoRenderer / gridVideoRenderer / shortsLockupViewModel. Ignores
/// playlists, mixes, ads and non-video entries.</summary>
public static class RecoFeedParser
{
    public static List<RecoCandidate> Parse(JsonDocument doc)
    {
        var list = new List<RecoCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Walk(doc.RootElement, list, seen);
        return list;
    }

    public static List<RecoCandidate> Parse(JsonElement root)
    {
        var list = new List<RecoCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Walk(root, list, seen);
        return list;
    }

    /// <summary>First continuation token in the payload (homepage more-items),
    /// or null when the page is exhausted.</summary>
    public static string? FindContinuationToken(JsonElement root)
    {
        string? token = null;
        void Walk(JsonElement n)
        {
            if (token is not null) return;
            switch (n.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var prop in n.EnumerateObject())
                    {
                        if (token is not null) return;
                        if (prop.NameEquals("continuationCommand") && prop.Value.ValueKind == JsonValueKind.Object
                            && prop.Value.TryGetProperty("token", out var tk) && tk.ValueKind == JsonValueKind.String)
                        {
                            token = tk.GetString();
                            return;
                        }
                        Walk(prop.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in n.EnumerateArray()) { if (token is not null) return; Walk(item); }
                    break;
            }
        }
        Walk(root);
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private static bool IsVideoId(string? id) =>
        id is { Length: 11 } && id.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-');

    private static void Walk(JsonElement node, List<RecoCandidate> list, HashSet<string> seen)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in node.EnumerateObject())
                {
                    if (prop.NameEquals("lockupViewModel") && prop.Value.ValueKind == JsonValueKind.Object)
                        TryLockup(prop.Value, list, seen);
                    else if (prop.NameEquals("videoRenderer") && prop.Value.ValueKind == JsonValueKind.Object)
                        TryVideoRenderer(prop.Value, list, seen);
                    else if (prop.NameEquals("gridVideoRenderer") && prop.Value.ValueKind == JsonValueKind.Object)
                        TryVideoRenderer(prop.Value, list, seen);
                    else if (prop.NameEquals("shortsLockupViewModel") && prop.Value.ValueKind == JsonValueKind.Object)
                        TryShorts(prop.Value, list, seen);
                    Walk(prop.Value, list, seen);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    Walk(item, list, seen);
                break;
        }
    }

    private static void TryLockup(JsonElement lk, List<RecoCandidate> list, HashSet<string> seen)
    {
        var type = Str(lk, "contentType");
        if (!string.Equals(type, "LOCKUP_CONTENT_TYPE_VIDEO", StringComparison.Ordinal)) return;
        var id = Str(lk, "contentId");
        if (!IsVideoId(id) || !seen.Add(id!)) return;

        string? title = null, channel = null, channelId = null, duration = null, views = null;
        if (lk.TryGetProperty("metadata", out var meta)
            && meta.TryGetProperty("lockupMetadataViewModel", out var md))
        {
            if (md.TryGetProperty("title", out var t) && t.TryGetProperty("content", out var tc))
                title = tc.GetString();

            if (md.TryGetProperty("metadata", out var m2)
                && m2.TryGetProperty("contentMetadataViewModel", out var cm)
                && cm.TryGetProperty("metadataRows", out var rows)
                && rows.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rows.EnumerateArray())
                {
                    if (!row.TryGetProperty("metadataParts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (!part.TryGetProperty("text", out var txt)
                            || !txt.TryGetProperty("content", out var content)) continue;
                        var s = content.GetString();
                        if (string.IsNullOrWhiteSpace(s)) continue;
                        if (s.Contains("view", StringComparison.OrdinalIgnoreCase)) views ??= s;
                        else channel ??= s;
                    }
                }
            }

            if (md.TryGetProperty("image", out var img)
                && img.TryGetProperty("decoratedAvatarViewModel", out var av)
                && av.TryGetProperty("rendererContext", out var rc))
            {
                channelId = TryBrowseId(rc) ?? channelId;
            }
        }

        // Duration badge ("34:32").
        if (lk.TryGetProperty("contentImage", out var ci)
            && ci.TryGetProperty("thumbnailViewModel", out var tv)
            && tv.TryGetProperty("overlays", out var overlays)
            && overlays.ValueKind == JsonValueKind.Array)
        {
            foreach (var ov in overlays.EnumerateArray())
            {
                if (!ov.TryGetProperty("thumbnailBottomOverlayViewModel", out var bo)) continue;
                if (!bo.TryGetProperty("badges", out var badges) || badges.ValueKind != JsonValueKind.Array) continue;
                foreach (var b in badges.EnumerateArray())
                {
                    if (!b.TryGetProperty("thumbnailBadgeViewModel", out var tb)) continue;
                    var txt = Str(tb, "text");
                    if (txt is not null && System.Text.RegularExpressions.Regex.IsMatch(txt, @"^\d+(:\d{2}){1,2}$"))
                    {
                        duration = txt;
                        break;
                    }
                }
            }
        }

        list.Add(new RecoCandidate(id!, title, channel, channelId, duration, views));
    }

    private static string? TryBrowseId(JsonElement rc)
    {
        try
        {
            return rc.GetProperty("commandContext").GetProperty("onTap")
                .GetProperty("innertubeCommand").GetProperty("browseEndpoint")
                .GetProperty("browseId").GetString();
        }
        catch { return null; }
    }

    private static void TryVideoRenderer(JsonElement vr, List<RecoCandidate> list, HashSet<string> seen)
    {
        var id = Str(vr, "videoId");
        if (!IsVideoId(id) || !seen.Add(id!)) return;
        string? title = null, channel = null, channelId = null, duration = null, views = null;
        if (vr.TryGetProperty("title", out var t) && t.TryGetProperty("runs", out var runs)
            && runs.ValueKind == JsonValueKind.Array && runs.GetArrayLength() > 0)
            title = runs[0].TryGetProperty("text", out var tc) ? tc.GetString() : null;
        if (vr.TryGetProperty("ownerText", out var ot) && ot.TryGetProperty("runs", out var oruns)
            && oruns.ValueKind == JsonValueKind.Array && oruns.GetArrayLength() > 0)
            channel = oruns[0].TryGetProperty("text", out var oc) ? oc.GetString() : null;
        try
        {
            channelId = vr.GetProperty("ownerText").GetProperty("runs")[0]
                .GetProperty("navigationEndpoint").GetProperty("browseEndpoint")
                .GetProperty("browseId").GetString();
        }
        catch { }
        if (vr.TryGetProperty("lengthText", out var lt)) duration = Str(lt, "simpleText");
        if (vr.TryGetProperty("viewCountText", out var vt)) views = Str(vt, "simpleText");
        list.Add(new RecoCandidate(id!, title, channel, channelId, duration, views));
    }

    private static void TryShorts(JsonElement s, List<RecoCandidate> list, HashSet<string> seen)
    {
        var id = Str(s, "entityId");
        if (!IsVideoId(id) || !seen.Add(id!)) return;
        string? title = null;
        try { title = s.GetProperty("overlayMetadata").GetProperty("primaryText").GetProperty("content").GetString(); }
        catch { }
        list.Add(new RecoCandidate(id!, title, null, null, null, null));
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
