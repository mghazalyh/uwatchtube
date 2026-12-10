using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using UWatchTube.Domain;

namespace UWatchTube.Api.Controllers;

/// <summary>Over-the-air iOS distribution (items 18/19): serves the current
/// signed IPA, an itms-services manifest, and version metadata read from the
/// IPA binary itself. No database access — works even when the DB is down.
/// OTA install requires HTTPS: use the public (zrok) base URL, not LAN.</summary>
[ApiController]
[Route("api/v1/ios")]
public sealed class IosDistController : ControllerBase
{
    private readonly UWatchTubeOptions _opts;
    private readonly ILogger<IosDistController> _logger;
    private readonly IWebHostEnvironment _env;

    public IosDistController(IOptions<UWatchTubeOptions> opts, IWebHostEnvironment env, ILogger<IosDistController> logger)
    {
        _opts = opts.Value; _env = env; _logger = logger;
    }

    private string IpaPath()
    {
        var p = _opts.IosDistPath;
        return Path.IsPathRooted(p) ? p : Path.Combine(_env.ContentRootPath, p);
    }

    /// <summary>JSON status: availability + version/build/size read from the IPA binary.</summary>
    [HttpGet("status")]
    public ActionResult<object> Status()
    {
        var path = IpaPath();
        if (!System.IO.File.Exists(path))
            return Ok(new
            {
                available = false,
                message = $"No IPA at {_opts.IosDistPath}. Copy the latest *-signed.ipa there on deploy.",
            });
        var info = IosDistReader.ReadInfo(path);
        var fi = new FileInfo(path);
        var pub = _opts.IosPublicBaseUrl.TrimEnd('/');
        return Ok(new
        {
            available = true,
            bundleId = info.BundleId,
            displayName = info.DisplayName,
            version = info.Version,
            build = info.Build,
            sizeBytes = fi.Length,
            updatedUtc = fi.LastWriteTimeUtc,
            fileName = fi.Name,
            downloadUrl = pub + "/api/v1/ios/ipa",
            manifestUrl = pub + "/api/v1/ios/manifest.plist",
            installUrl = $"itms-services://?action=download-manifest&url={Uri.EscapeDataString(pub + "/api/v1/ios/manifest.plist")}",
        });
    }

    /// <summary>Streams the current signed IPA (item 19). Range-capable so
    /// flaky mobile connections can resume the download.</summary>
    [HttpGet("ipa")]
    [HttpHead("ipa")]
    public IActionResult Ipa()
    {
        var path = IpaPath();
        if (!System.IO.File.Exists(path))
            return NotFound(new { code = "ipa_missing", message = $"No IPA at {_opts.IosDistPath}." });
        var fi = new FileInfo(path);
        Response.Headers.AcceptRanges = "bytes";
        Response.Headers.CacheControl = "no-cache";
        return PhysicalFile(path, "application/octet-stream", "UWatchTubeiOS.ipa",
            lastModified: fi.LastWriteTimeUtc, entityTag: null, enableRangeProcessing: true);
    }

    /// <summary>Apple OTA manifest for itms-services one-tap install (item 18).</summary>
    [HttpGet("manifest.plist")]
    public IActionResult Manifest()
    {
        var path = IpaPath();
        if (!System.IO.File.Exists(path))
            return NotFound(new { code = "ipa_missing", message = $"No IPA at {_opts.IosDistPath}." });
        IosDistReader.AppInfo info;
        try { info = IosDistReader.ReadInfo(path); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OTA manifest: failed to read IPA info");
            return StatusCode(500, new { code = "ipa_unreadable", message = "IPA exists but its Info.plist could not be read." });
        }
        var pub = _opts.IosPublicBaseUrl.TrimEnd('/');
        var xml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\"><dict><key>items</key><array><dict>" +
            "<key>assets</key><array><dict>" +
            "<key>kind</key><string>software-package</string>" +
            $"<key>url</key><string>{System.Security.SecurityElement.Escape(pub + "/api/v1/ios/ipa")}</string>" +
            "</dict></array>" +
            "<key>metadata</key><dict>" +
            $"<key>bundle-identifier</key><string>{System.Security.SecurityElement.Escape(info.BundleId)}</string>" +
            $"<key>bundle-version</key><string>{System.Security.SecurityElement.Escape(info.Version)}</string>" +
            "<key>kind</key><string>software</string>" +
            $"<key>title</key><string>{System.Security.SecurityElement.Escape(info.DisplayName)}</string>" +
            "</dict></dict></array></dict></plist>";
        Response.Headers.CacheControl = "no-cache";
        return Content(xml, "text/xml");
    }
}

/// <summary>Reads app identity from an IPA binary (Payload/*.app/Info.plist).
/// Pure file logic — unit-testable without a database.</summary>
public static class IosDistReader
{
    public sealed record AppInfo(string BundleId, string DisplayName, string Version, string Build);

    public static AppInfo ReadInfo(string ipaPath)
    {
        using var zip = ZipFile.OpenRead(ipaPath);
        var entry = zip.Entries.FirstOrDefault(e =>
            e.FullName.StartsWith("Payload/", StringComparison.OrdinalIgnoreCase) &&
            e.FullName.EndsWith(".app/Info.plist", StringComparison.OrdinalIgnoreCase));
        if (entry is null) throw new InvalidDataException("IPA has no Payload/*.app/Info.plist.");
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        Dictionary<string, string> vals = IsBplist(bytes)
            ? BplistReader.ReadTopDict(bytes)
            : ReadXmlPlist(bytes);
        if (!vals.TryGetValue("CFBundleIdentifier", out var bundleId) || string.IsNullOrWhiteSpace(bundleId))
            throw new InvalidDataException("Info.plist has no CFBundleIdentifier.");
        vals.TryGetValue("CFBundleDisplayName", out var display);
        if (string.IsNullOrWhiteSpace(display)) vals.TryGetValue("CFBundleName", out display);
        vals.TryGetValue("CFBundleShortVersionString", out var version);
        vals.TryGetValue("CFBundleVersion", out var build);
        return new AppInfo(bundleId, display ?? string.Empty, version ?? string.Empty, build ?? string.Empty);
    }

    private static bool IsBplist(byte[] bytes)
        => bytes.Length > 8 && bytes[0] == (byte)'b' && bytes[1] == (byte)'p'
            && bytes[2] == (byte)'l' && bytes[3] == (byte)'i'
            && bytes[4] == (byte)'s' && bytes[5] == (byte)'t';

    private static Dictionary<string, string> ReadXmlPlist(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        var doc = XDocument.Load(ms);
        var dict = doc.Root?.Element("dict")
            ?? throw new InvalidDataException("Info.plist has no root dict.");
        var out_ = new Dictionary<string, string>(StringComparer.Ordinal);
        var elems = dict.Elements().ToList();
        for (int i = 0; i + 1 < elems.Count; i += 2)
        {
            if (elems[i].Name == "key")
                out_[elems[i].Value] = elems[i + 1].Value;
        }
        return out_;
    }
}

/// <summary>Minimal Apple binary-plist reader (Xcode compiles Info.plist to
/// bplist in the .app). Handles the dict-of-scalars shape we need.</summary>
internal static class BplistReader
{
    public static Dictionary<string, string> ReadTopDict(byte[] bytes)
    {
        if (bytes.Length < 42) throw new InvalidDataException("Truncated bplist.");
        int offSize = bytes[bytes.Length - 32 + 6];
        int refSize = bytes[bytes.Length - 32 + 7];
        long numObjects = ReadBig(bytes, bytes.Length - 32 + 8, 8);
        long topObject = ReadBig(bytes, bytes.Length - 32 + 16, 8);
        long tableOffset = ReadBig(bytes, bytes.Length - 32 + 24, 8);
        if (numObjects is <= 0 or > 100000) throw new InvalidDataException("Bad bplist object count.");
        var offsets = new long[numObjects];
        for (long i = 0; i < numObjects; i++)
            offsets[i] = ReadBig(bytes, (int)tableOffset + (int)(i * offSize), offSize);

        long RefAt(int pos) => ReadBig(bytes, pos, refSize);

        object Resolve(long index)
        {
            int pos = (int)offsets[index];
            byte marker = bytes[pos];
            int type = (marker >> 4) & 0xF, info = marker & 0xF;
            int Len()
            {
                if (info != 0xF) return info;
                int ilen = 1 << (bytes[pos + 1] & 0xF);
                return (int)ReadBig(bytes, pos + 2, ilen);
            }
            int Hdr() => info != 0xF ? 1 : 2 + (1 << (bytes[pos + 1] & 0xF));
            return type switch
            {
                0x0 when info is 0x0 or 0xF => (object)false,
                0x0 when info == 0x8 => false,
                0x0 when info == 0x9 => true,
                0x1 => ReadBig(bytes, pos + 1, 1 << info),
                0x2 => ReadDouble(bytes, pos + 1, 1 << info),
                0x3 => ReadDate(bytes, pos + 1),
                0x4 => bytes[(pos + Hdr())..(pos + Hdr() + Len())],
                0x5 => System.Text.Encoding.ASCII.GetString(bytes, pos + Hdr(), Len()),
                0x6 => System.Text.Encoding.BigEndianUnicode.GetString(bytes, pos + Hdr(), Len() * 2),
                0xA => Enumerable.Range(0, Len()).Select(i => Resolve(RefAt(pos + 1 + i * refSize))).ToList(),
                0xD => ReadDict(bytes, pos, Len(), refSize, Resolve),
                _ => throw new InvalidDataException($"Unsupported bplist object 0x{marker:X2}."),
            };
        }

        if (topObject < 0 || topObject >= numObjects)
            throw new InvalidDataException("Bad bplist top object.");
        if (Resolve(topObject) is not Dictionary<string, object?> d)
            throw new InvalidDataException("bplist top object is not a dict.");
        return d.ToDictionary(kv => kv.Key,
            kv => kv.Value switch
            {
                string s => s,
                long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
                double v => v.ToString(System.Globalization.CultureInfo.InvariantCulture),
                bool b => b ? "true" : "false",
                DateTimeOffset dt => dt.ToString("o"),
                _ => string.Empty,
            }, StringComparer.Ordinal);
    }

    private static Dictionary<string, object?> ReadDict(byte[] bytes, int pos, int count,
        int refSize, Func<long, object> resolve)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            long ki = ReadBig(bytes, pos + 1 + i * refSize, refSize);
            long vi = ReadBig(bytes, pos + 1 + (count + i) * refSize, refSize);
            var k = resolve(ki) as string ?? string.Empty;
            d[k] = resolve(vi);
        }
        return d;
    }

    private static long ReadBig(byte[] bytes, int pos, int n)
    {
        long v = 0;
        for (int i = 0; i < n; i++) v = (v << 8) | bytes[pos + i];
        return v;
    }

    private static double ReadDouble(byte[] bytes, int pos, int n)
    {
        if (n == 4)
        {
            var b = bytes[pos..(pos + 4)];
            if (BitConverter.IsLittleEndian) Array.Reverse(b);
            return BitConverter.ToSingle(b, 0);
        }
        var b8 = bytes[pos..(pos + 8)];
        if (BitConverter.IsLittleEndian) Array.Reverse(b8);
        return BitConverter.ToDouble(b8, 0);
    }

    private static DateTimeOffset ReadDate(byte[] bytes, int pos)
    {
        var b = bytes[pos..(pos + 8)];
        if (BitConverter.IsLittleEndian) Array.Reverse(b);
        double secs = BitConverter.ToDouble(b, 0);
        return DateTimeOffset.FromUnixTimeSeconds(978307200).AddSeconds(secs);
    }
}
