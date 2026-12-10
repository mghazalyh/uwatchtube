using System.Text.RegularExpressions;

namespace UWatchTube.Domain;

/// <summary>Parses YouTube channel ID, handle, or URL into canonical pieces.</summary>
public static class YouTubeChannelResolver
{
    private static readonly Regex ChannelIdRegex = new(@"^UC[A-Za-z0-9_-]{10,}$", RegexOptions.Compiled);
    private static readonly Regex HandleRegex = new(@"^@?[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled);

    public sealed record ParseResult(string? ChannelId, string? Handle, string? Url, string InputKind);

    /// <exception cref="ArgumentException">When input is null/empty or unrecognized.</exception>
    public static ParseResult Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("Channel input must not be empty.", nameof(input));
        var trimmed = input.Trim();

        // Raw channel ID.
        if (ChannelIdRegex.IsMatch(trimmed))
            return new ParseResult(trimmed, null, $"https://www.youtube.com/channel/{trimmed}", "channelId");

        // Handle like @SomeName or SomeName.
        if (trimmed.StartsWith("@", StringComparison.Ordinal))
        {
            var handle = trimmed;
            if (!HandleRegex.IsMatch(handle))
                throw new ArgumentException($"Unrecognized channel handle: {input}", nameof(input));
            return new ParseResult(null, handle, $"https://www.youtube.com/{handle}", "handle");
        }

        // URL forms.
        if (trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var host = uri.Host.ToLowerInvariant();
            if (!host.Contains("youtube.com") && !host.Contains("youtu.be"))
                throw new ArgumentException($"URL is not a YouTube URL: {input}", nameof(input));
            var path = uri.AbsolutePath.Trim('/');
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2 && segments[0].Equals("channel", StringComparison.OrdinalIgnoreCase))
            {
                var id = segments[1];
                if (!ChannelIdRegex.IsMatch(id))
                    throw new ArgumentException($"Invalid channel ID in URL: {input}", nameof(input));
                return new ParseResult(id, null, trimmed, "channelUrl");
            }
            if (segments.Length >= 1 && segments[0].StartsWith("@", StringComparison.Ordinal))
                return new ParseResult(null, segments[0], trimmed, "handleUrl");
            if (segments.Length >= 2 && (segments[0].Equals("c", StringComparison.OrdinalIgnoreCase)
                || segments[0].Equals("user", StringComparison.OrdinalIgnoreCase)))
                return new ParseResult(null, "@" + segments[1], trimmed, "legacyUrl");
            if (segments.Length >= 1 && segments[0].Equals("watch", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Video watch URLs cannot be used to add a channel. Use the channel URL, handle, or channel ID.", nameof(input));
            // Fallback: treat last segment as handle-ish.
            if (segments.Length == 1 && HandleRegex.IsMatch("@" + segments[0]))
                return new ParseResult(null, "@" + segments[0], trimmed, "handleUrl");
            throw new ArgumentException($"Could not resolve a channel from URL: {input}", nameof(input));
        }

        // Bare handle without @.
        if (HandleRegex.IsMatch("@" + trimmed) && !trimmed.Contains(' ') && !trimmed.Contains('/'))
            return new ParseResult(null, "@" + trimmed.TrimStart('@'), $"https://www.youtube.com/@{trimmed.TrimStart('@')}", "handle");

        throw new ArgumentException($"Unrecognized channel identifier: {input}", nameof(input));
    }

    public static string UploadsPlaylistIdFor(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId) || !channelId.StartsWith("UC", StringComparison.Ordinal))
            throw new ArgumentException("Channel ID must start with UC.", nameof(channelId));
        return "UU" + channelId.Substring(2);
    }

    public static string StorageKeyFor(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
            throw new ArgumentException("Channel ID required.", nameof(channelId));
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            if (channelId.Contains(c))
                throw new ArgumentException($"Channel ID contains invalid character '{c}'.", nameof(channelId));
        }
        return channelId.Trim();
    }
}
