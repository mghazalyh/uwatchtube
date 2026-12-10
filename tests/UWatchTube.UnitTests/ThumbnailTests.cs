using UWatchTube.Domain;

namespace UWatchTube.UnitTests;

public sealed class ThumbnailImagesTests
{
    private static readonly byte[] Jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05 };
    private static readonly byte[] Png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
    private static readonly byte[] Webp = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50, 0x56, 0x50 };
    private static readonly byte[] Avif = new byte[] { 0x00, 0x00, 0x00, 0x20, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66, 0x00, 0x00 };
    private static readonly byte[] Html = System.Text.Encoding.ASCII.GetBytes("<html><body>nope</body></html>......");

    [Fact]
    public void ContentType_Matches_Extension()
    {
        Assert.Equal("image/jpeg", ThumbnailImages.ContentTypeForExtension(".jpg"));
        Assert.Equal("image/jpeg", ThumbnailImages.ContentTypeForExtension(".JPEG"));
        Assert.Equal("image/png", ThumbnailImages.ContentTypeForExtension(".png"));
        Assert.Equal("image/webp", ThumbnailImages.ContentTypeForExtension(".webp"));
        Assert.Equal("image/avif", ThumbnailImages.ContentTypeForExtension(".avif"));
        Assert.Equal("application/octet-stream", ThumbnailImages.ContentTypeForExtension(".bmp"));
        Assert.Equal("image/jpeg", ThumbnailImages.ContentTypeForFileName("thumbnail.jpg"));
        Assert.Equal("image/webp", ThumbnailImages.ContentTypeForFileName("UC1/vid/thumbnail.webp"));
    }

    [Fact]
    public void Detect_Recognizes_Jpeg_Png_WebP_Avif()
    {
        Assert.Equal((".jpg", "image/jpeg"), ThumbnailImages.DetectImageInfo(Jpeg));
        Assert.Equal((".png", "image/png"), ThumbnailImages.DetectImageInfo(Png));
        Assert.Equal((".webp", "image/webp"), ThumbnailImages.DetectImageInfo(Webp));
        Assert.Equal((".avif", "image/avif"), ThumbnailImages.DetectImageInfo(Avif));
    }

    [Fact]
    public void Detect_Rejects_Html_Empty_Short()
    {
        Assert.Null(ThumbnailImages.DetectImageInfo(Html));
        Assert.Null(ThumbnailImages.DetectImageInfo(Array.Empty<byte>()));
        Assert.Null(ThumbnailImages.DetectImageInfo(new byte[] { 0xFF, 0xD8 }));
        Assert.False(ThumbnailImages.IsValidImageBytes(Html));
        Assert.False(ThumbnailImages.IsValidImageBytes(null));
        Assert.False(ThumbnailImages.IsValidImageBytes(Array.Empty<byte>()));
        Assert.True(ThumbnailImages.IsValidImageBytes(Jpeg));
    }

    [Fact]
    public void Candidates_Prefer_Highest_First()
    {
        var c = ThumbnailImages.CandidatesFor("abc123XYZ_-");
        Assert.Equal(5, c.Count);
        Assert.Contains("maxresdefault.jpg", c[0]);
        Assert.Contains(c, u => u.Contains("hqdefault.jpg"));
        foreach (var u in c) Assert.Contains("abc123XYZ_-", u);
    }

    [Fact]
    public void Thumbnail_Paths_Use_Correct_Filenames()
    {
        Assert.Equal("UC1/vid1/thumbnail.jpg", StoragePaths.ThumbnailRelativePath("UC1", "vid1"));
        Assert.Equal("UC1/vid1/thumbnail.webp",
            StoragePaths.ThumbnailRelativePathForExtension("UC1", "vid1", ".webp"));
        Assert.Equal("UC1/vid1/thumbnail.png",
            StoragePaths.ThumbnailRelativePathForExtension("UC1", "vid1", ".png"));
        Assert.Throws<ArgumentException>(() => StoragePaths.ThumbnailRelativePathForExtension("UC1", "vid1", "webp"));
    }

    [Fact]
    public void Dedupe_Keys_Are_Per_Video()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.Equal(JobDedupeKeys.Thumbnail(a), JobDedupeKeys.Thumbnail(a));
        Assert.NotEqual(JobDedupeKeys.Thumbnail(a), JobDedupeKeys.Thumbnail(b));
        Assert.StartsWith("thumbnail:", JobDedupeKeys.Thumbnail(a));
    }
}
