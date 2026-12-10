using UWatchTube.Api.Controllers;

namespace UWatchTube.ApiTests;

/// <summary>OTA distribution reads app identity from the IPA binary itself
/// (item 19). Skipped when the signed IPA isn't beside the checkout.</summary>
public sealed class IosDistReaderTests
{
    private static string? FindIpa()
    {
        // tests/UWatchTube.ApiTests/bin/<cfg>/<tfm> -> repo subdir uwatchtube/
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "ios", "UWatchTubeiOS", "UWatchTubeiOS-signed.ipa");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    [Fact]
    public void ReadInfo_ReturnsCurrentBundleIdentity()
    {
        var ipa = FindIpa();
        if (!File.Exists(ipa)) return; // signed IPA not beside checkout; nothing to check.
        var info = IosDistReader.ReadInfo(ipa!);
        Assert.Equal("app.date2513.meerkat9435", info.BundleId);
        Assert.False(string.IsNullOrWhiteSpace(info.Version));
        Assert.False(string.IsNullOrWhiteSpace(info.Build));
        Assert.False(string.IsNullOrWhiteSpace(info.DisplayName));
    }

    [Fact]
    public void ReadInfo_MissingPlist_Throws()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tmp, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
            Assert.ThrowsAny<Exception>(() => IosDistReader.ReadInfo(tmp));
        }
        finally { File.Delete(tmp); }
    }
}
