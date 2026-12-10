namespace UWatchTube.Domain;

/// <summary>
/// Format-aware thumbnail helpers. YouTube/yt-dlp thumbnails are usually JPEG
/// but PNG/WebP/AVIF occur; never assume ".jpg" or "image/jpeg".
/// </summary>
public static class ThumbnailImages
{
    public static string ContentTypeForExtension(string? extension)
    {
        return extension?.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".avif" => "image/avif",
            ".gif" => "image/gif",
            _ => "application/octet-stream",
        };
    }

    public static string ContentTypeForFileName(string? fileName)
        => ContentTypeForExtension(string.IsNullOrWhiteSpace(fileName) ? null : Path.GetExtension(fileName));

    public static string ExtensionForContentType(string? contentType)
    {
        return contentType?.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/avif" => ".avif",
            "image/gif" => ".gif",
            _ => ".jpg",
        };
    }

    /// <summary>Detects image type from magic bytes. Returns extension + content type, or null if unrecognized.</summary>
    public static (string Extension, string ContentType)? DetectImageInfo(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 12) return null;
        // JPEG: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return (".jpg", "image/jpeg");
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return (".png", "image/png");
        // WebP: RIFF....WEBP
        if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return (".webp", "image/webp");
        // AVIF: ....ftypavif
        if (bytes.Length >= 12 && bytes[4] == 0x66 && bytes[5] == 0x74 && bytes[6] == 0x79 && bytes[7] == 0x70
            && bytes[8] == 0x61 && bytes[9] == 0x76 && bytes[10] == 0x69 && bytes[11] == 0x66)
            return (".avif", "image/avif");
        // GIF: GIF87a / GIF89a
        if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            return (".gif", "image/gif");
        return null;
    }

    public static bool IsValidImageBytes(byte[]? bytes)
        => bytes is not null && bytes.Length > 0 && DetectImageInfo(bytes) is not null;

    public static string FileNameForContentType(string? contentType)
        => "thumbnail" + ExtensionForContentType(contentType);

    /// <summary>
    /// Ordered YouTube thumbnail candidates, highest resolution first.
    /// Callers must try in order and fall back on permanent 404s; never fabricate
    /// names outside this list without validating the response.
    /// </summary>
    public static IReadOnlyList<string> CandidatesFor(string youtubeVideoId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(youtubeVideoId);
        var id = Uri.EscapeDataString(youtubeVideoId);
        return new[]
        {
            $"https://i.ytimg.com/vi/{id}/maxresdefault.jpg",
            $"https://i.ytimg.com/vi/{id}/sddefault.jpg",
            $"https://i.ytimg.com/vi/{id}/hqdefault.jpg",
            $"https://i.ytimg.com/vi/{id}/mqdefault.jpg",
            $"https://i.ytimg.com/vi/{id}/default.jpg",
        };
    }
}
