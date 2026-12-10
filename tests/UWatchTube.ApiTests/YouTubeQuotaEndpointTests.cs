using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace UWatchTube.ApiTests;

public sealed class YouTubeQuotaEndpointTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public YouTubeQuotaEndpointTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    [Fact]
    public async Task Diagnostics_IncludesCachedQuotaWithoutBlocking()
    {
        var sw = Stopwatch.StartNew();
        var raw = await Client().GetStringAsync("/api/v1/diagnostics");
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 5000, $"diagnostics took {sw.ElapsedMilliseconds} ms");
        Assert.DoesNotContain("Bearer ", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private_key", raw, StringComparison.OrdinalIgnoreCase);
        var doc = JsonDocument.Parse(raw);
        Assert.True(doc.RootElement.TryGetProperty("youTubeQuota", out var quota), "missing youTubeQuota");
        Assert.Equal("missing-config", quota.GetProperty("status").GetString());
        Assert.Equal("google-cloud-monitoring", quota.GetProperty("source").GetString());
        Assert.False(string.IsNullOrWhiteSpace(quota.GetProperty("resetAtPt").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(quota.GetProperty("resetAtSgt").GetString()));
        Assert.Equal(0, quota.GetProperty("buckets").GetArrayLength());
        Assert.Contains("quota", quota.GetProperty("instructions").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task QuotaEndpoint_ReturnsMissingConfigAndDoesNotLeakSecrets()
    {
        var sw = Stopwatch.StartNew();
        var raw = await Client().GetStringAsync("/api/v1/diagnostics/youtube-quota");
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 3000, $"quota endpoint took {sw.ElapsedMilliseconds} ms");
        Assert.DoesNotContain("AIza", raw, StringComparison.Ordinal);
        var doc = JsonDocument.Parse(raw);
        Assert.Equal("missing-config", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.TryGetProperty("asOfUtc", out _));
        Assert.True(doc.RootElement.TryGetProperty("quotaDayLocalDate", out _));
    }

    [Fact]
    public async Task QuotaEndpoint_ReturnsJsonContentTypeNotSpaFallback()
    {
        using var resp = await Client().GetAsync("/api/v1/diagnostics/youtube-quota");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
        var raw = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<!doctype html", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<html", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FastDiagnostics_IncludesQuotaSnapshot()
    {
        var doc = await Client().GetFromJsonAsync<JsonDocument>("/api/v1/diagnostics/fast");
        Assert.True(doc!.RootElement.TryGetProperty("youTubeQuota", out var quota));
        Assert.Equal("missing-config", quota.GetProperty("status").GetString());
    }
}
