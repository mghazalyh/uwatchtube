using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace UWatchTube.ApiTests;

public sealed class DiagnosticsApiTests : IClassFixture<CustomFactory>
{
    private readonly CustomFactory _factory;
    public DiagnosticsApiTests(CustomFactory factory) => _factory = factory;
    private HttpClient Client() => _factory.CreateClient();

    [Fact]
    public async Task Fast_ReturnsQuickly_AndIncludesAuthoritativeStorage()
    {
        var client = Client();
        var sw = Stopwatch.StartNew();
        var res = await client.GetAsync("/api/v1/diagnostics/fast");
        sw.Stop();
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"fast diagnostics took {sw.ElapsedMilliseconds} ms");
        var doc = await res.Content.ReadFromJsonAsync<JsonDocument>();
        var root = doc!.RootElement;
        Assert.True(root.TryGetProperty("generatedAt", out _));
        Assert.True(root.TryGetProperty("storage", out var storage));
        Assert.True(storage.TryGetProperty("state", out var state));
        Assert.False(string.IsNullOrWhiteSpace(state.GetString()));
        Assert.True(storage.GetProperty("snapshotAgeSeconds").GetInt64() >= 0);
        Assert.True(root.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task StorageSnapshot_ExposesSelfHealFields()
    {
        var doc = await Client().GetFromJsonAsync<JsonDocument>("/api/v1/diagnostics/storage");
        var r = doc!.RootElement;
        foreach (var key in new[] { "storageState", "storageVerified", "nasIdentityVerified",
                     "mediaRootSentinelOk", "videosMarkedDownloaded", "pausedStorageJobs",
                     "snapshotGeneratedAt", "isStale" })
        {
            Assert.True(r.TryGetProperty(key, out _), $"missing {key}");
        }
    }

    [Fact]
    public async Task Recovery_IsIdempotentOrReportsHealthy()
    {
        var client = Client();
        var first = await client.PostAsync("/api/v1/diagnostics/storage/recover", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var second = await client.PostAsync("/api/v1/diagnostics/storage/recover", null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var body = await second.Content.ReadFromJsonAsync<JsonDocument>();
        var root = body!.RootElement;
        // Healthy storage must report no action; otherwise the second call is debounced/in-progress.
        Assert.True(
            root.TryGetProperty("requested", out var requested) && requested.GetBoolean() == false,
            "second recovery request should not request another recovery");
    }

    [Fact]
    public async Task Alerts_ReportsConfigurationWithoutSecrets()
    {
        var raw = await Client().GetStringAsync("/api/v1/diagnostics/alerts");
        Assert.DoesNotContain("alpha4", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", raw, StringComparison.OrdinalIgnoreCase);
        var doc = JsonDocument.Parse(raw);
        Assert.True(doc.RootElement.TryGetProperty("alertChannelConfigured", out _));
        Assert.True(doc.RootElement.TryGetProperty("activeIncidents", out _));
    }

    [Fact]
    public async Task RecoveryHistory_Paginates()
    {
        var res = await Client().GetAsync("/api/v1/diagnostics/recovery?page=1&pageSize=5");
        var raw = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, raw);
        var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        Assert.Equal(1, r.GetProperty("page").GetInt32());
        Assert.True(r.GetProperty("pageSize").GetInt32() <= 5);
        Assert.True(r.GetProperty("items").GetArrayLength() <= 5);
    }

    [Fact]
    public async Task JobsSummary_IncludesQueueAndLatestJobs()
    {
        var res = await Client().GetAsync("/api/v1/diagnostics/jobs/summary");
        var raw = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, raw);
        var doc = JsonDocument.Parse(raw);
        var r = doc.RootElement;
        Assert.True(r.TryGetProperty("queuedJobs", out _));
        Assert.True(r.TryGetProperty("pausedStorageJobs", out _));
        Assert.True(r.TryGetProperty("latestRecoveryVerification", out _));
    }

    [Fact]
    public async Task Audit_EnqueueDeduplicatesAndIsObservable()
    {
        var client = Client();
        var first = await client.PostAsync("/api/v1/diagnostics/storage/audit", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var a = await first.Content.ReadFromJsonAsync<JsonDocument>();
        var jobId = a!.RootElement.GetProperty("jobId").GetGuid();

        var second = await client.PostAsync("/api/v1/diagnostics/storage/audit", null);
        var b = await second.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(b!.RootElement.GetProperty("alreadyRunning").GetBoolean());
        Assert.Equal(jobId, b.RootElement.GetProperty("jobId").GetGuid());

        var status = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/diagnostics/storage/audit/{jobId}");
        Assert.Equal(jobId, status!.RootElement.GetProperty("jobId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(status.RootElement.GetProperty("status").GetString()));
    }
}
