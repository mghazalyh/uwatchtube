using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure.Quota;

namespace UWatchTube.ApiTests;

/// <summary>Provider semantics: an HTTP 403 from Cloud Monitoring is an
/// authenticated provider failure, not an empty timeSeries result.</summary>
public sealed class QuotaProviderFailureTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-22T20:00:00Z");

    [Fact]
    public async Task Usage_403BillingDisabled_ClassifiesBillingRequired()
    {
        const string body = """
        {"error":{"code":403,"status":"PERMISSION_DENIED",
          "message":"This API method requires billing to be enabled.",
          "details":[{"reason":"BILLING_DISABLED"}]}}
        """;
        var api = NewApi(HttpStatusCode.Forbidden, body);

        var result = await api.QueryUsageAsync("dark-pipe", "token", Now.AddHours(-1), Now);

        Assert.Empty(result.Samples);
        var failure = Assert.IsType<GoogleQuotaFailure>(result.Failure);
        Assert.Equal(GoogleQuotaErrorCategory.BillingRequired, failure.Category);
        Assert.Equal(403, failure.HttpStatus);
        Assert.Equal("billing-required", failure.CategoryCode);
        Assert.Contains("billing", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("This API method", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer", result.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Usage_403WithoutBilling_ClassifiesPermissionDenied()
    {
        const string body = """
        {"error":{"code":403,"status":"PERMISSION_DENIED",
          "message":"Permission monitoring.timeSeries.list denied."}}
        """;
        var api = NewApi(HttpStatusCode.Forbidden, body);

        var result = await api.QueryUsageAsync("p", "token", Now.AddHours(-1), Now);

        var failure = Assert.IsType<GoogleQuotaFailure>(result.Failure);
        Assert.Equal(GoogleQuotaErrorCategory.PermissionDenied, failure.Category);
        Assert.Equal(403, failure.HttpStatus);
        Assert.Equal("permission-denied", failure.CategoryCode);
        Assert.DoesNotContain("monitoring.timeSeries.list", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Usage_200EmptyTimeSeries_IsNoSeriesNotFailure()
    {
        var api = NewApi(HttpStatusCode.OK, """{"timeSeries":[]}""");

        var result = await api.QueryUsageAsync("p", "token", Now.AddHours(-1), Now);

        Assert.Empty(result.Samples);
        Assert.Null(result.Failure);
        Assert.Null(result.Error);
        Assert.False(result.AnySeriesFound);
    }

    [Fact]
    public async Task Usage_Timeout_IsDistinctFromNoSeries()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException("simulated timeout"));
        var api = new GoogleQuotaApi(new StubFactory(handler),
            Options.Create(QuotaOptions()), NullLogger<GoogleQuotaApi>.Instance);

        var result = await api.QueryUsageAsync("p", "token", Now.AddHours(-1), Now);

        var failure = Assert.IsType<GoogleQuotaFailure>(result.Failure);
        Assert.Equal(GoogleQuotaErrorCategory.Timeout, failure.Category);
        Assert.Equal("timeout", failure.CategoryCode);
        Assert.NotEqual("no-series", failure.CategoryCode);
    }

    [Fact]
    public void DescribeFailure_NeverIncludesRawProviderMessage()
    {
        var message = GoogleQuotaApi.DescribeFailure(GoogleQuotaErrorCategory.BillingRequired, 403);
        Assert.Contains("billing", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("403", message, StringComparison.Ordinal);
        Assert.DoesNotContain("AIza", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer", message, StringComparison.OrdinalIgnoreCase);
    }

    private static GoogleQuotaApi NewApi(HttpStatusCode status, string body)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        });
        return new GoogleQuotaApi(new StubFactory(handler),
            Options.Create(QuotaOptions()), NullLogger<GoogleQuotaApi>.Instance);
    }

    private static UWatchTubeOptions QuotaOptions() => new()
    {
        GoogleCloudProjectId = "p",
        YouTubeQuotaCacheSeconds = 60,
        YouTubeQuotaStaleMinutes = 10,
        YouTubeQuotaRefreshMinutes = 5,
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }
}
