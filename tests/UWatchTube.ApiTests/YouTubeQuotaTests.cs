using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure.Quota;

namespace UWatchTube.ApiTests;

public sealed class YouTubeQuotaTests
{
    private const string PrimaryMetric = "youtube.googleapis.com/queries";
    private const string SearchMetric = "youtube.googleapis.com/search_list";
    private const string VideoMetric = "youtube.googleapis.com/video_insert";
    private const string PrimaryLimitName = "Queries per day";
    private const string SearchLimitName = "Search Queries per day";
    private const string VideoLimitName = "Video Uploads per day";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-22T20:00:00Z");

    [Fact]
    public void QuotaDay_IsDstAwarePacificMidnight()
    {
        var winter = PacificQuotaDay.ForInstant(DateTimeOffset.Parse("2026-01-15T12:00:00Z"));
        Assert.Equal(DateTimeOffset.Parse("2026-01-15T08:00:00Z"), winter.StartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-01-16T08:00:00Z"), winter.EndUtc);
        Assert.Equal(TimeSpan.FromHours(24), winter.Length);

        var spring = PacificQuotaDay.ForInstant(DateTimeOffset.Parse("2026-03-08T12:00:00Z"));
        Assert.Equal(DateTimeOffset.Parse("2026-03-08T08:00:00Z"), spring.StartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-03-09T07:00:00Z"), spring.EndUtc);
        Assert.Equal(TimeSpan.FromHours(23), spring.Length);

        var fall = PacificQuotaDay.ForInstant(DateTimeOffset.Parse("2026-11-01T12:00:00Z"));
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T07:00:00Z"), fall.StartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T08:00:00Z"), fall.EndUtc);
        Assert.Equal(TimeSpan.FromHours(25), fall.Length);
    }

    [Fact]
    public void QuotaDay_ReportsResetInPtAndSgt()
    {
        var winter = PacificQuotaDay.ForInstant(DateTimeOffset.Parse("2026-01-15T12:00:00Z"));
        Assert.Contains("2026-01-16 00:00 PST", winter.ResetAtPt.ToString("yyyy-MM-dd HH:mm") + " PST");
        Assert.Equal("2026-01-16 16:00 SGT", PacificQuotaDay.FormatSgt(winter.EndUtc));

        var summer = PacificQuotaDay.ForInstant(DateTimeOffset.Parse("2026-07-15T12:00:00Z"));
        Assert.Contains("PDT", PacificQuotaDay.FormatPt(summer.EndUtc));
        Assert.Equal("2026-07-16 15:00 SGT", PacificQuotaDay.FormatSgt(summer.EndUtc));
    }

    [Fact]
    public void ParseUsageJson_SumsRateDeltaPointsAcrossSeries()
    {
        const string json = """
        {
          "timeSeries": [
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/rate/net_usage",
                          "labels": { "quota_metric": "youtube.googleapis.com/queries", "limit_name": "Queries per day", "method": "channels.list" } },
              "resource": { "type": "consumer_quota", "labels": { "service": "youtube.googleapis.com" } },
              "points": [
                { "interval": { "startTime": "2026-11-22T08:00:00Z", "endTime": "2026-11-22T08:01:00Z" }, "value": { "int64Value": "5" } },
                { "interval": { "startTime": "2026-11-22T08:01:00Z", "endTime": "2026-11-22T08:02:00Z" }, "value": { "int64Value": "7" } }
              ]
            },
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/rate/net_usage",
                          "labels": { "quota_metric": "youtube.googleapis.com/queries", "limit_name": "Queries per day", "method": "videos.list" } },
              "resource": { "type": "consumer_quota", "labels": { "service": "youtube.googleapis.com" } },
              "points": [
                { "interval": { "startTime": "2026-11-22T08:02:00Z", "endTime": "2026-11-22T08:03:00Z" }, "value": { "int64Value": "3" } }
              ]
            },
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/rate/net_usage",
                          "labels": { "quota_metric": "youtube.googleapis.com/search_list", "limit_name": "Search Queries per day" } },
              "resource": { "type": "consumer_quota", "labels": { "service": "youtube.googleapis.com" } },
              "points": [
                { "interval": { "startTime": "2026-11-22T08:02:00Z", "endTime": "2026-11-22T08:03:00Z" }, "value": { "int64Value": "2" } }
              ]
            }
          ]
        }
        """;

        var result = GoogleQuotaApi.ParseUsageJson(json);
        Assert.True(result.AnySeriesFound);
        Assert.Equal(2, result.Samples.Count);
        Assert.Equal(15, result.Samples.Single(s => s.QuotaMetric == PrimaryMetric).Units);
        Assert.Equal(2, result.Samples.Single(s => s.QuotaMetric == SearchMetric).Units);
        Assert.Equal(PrimaryLimitName, result.Samples.Single(s => s.QuotaMetric == PrimaryMetric).LimitName);
        Assert.Equal(2, result.ObservedSeries!.Count);
        Assert.Equal(DateTimeOffset.Parse("2026-11-22T08:03:00Z"), result.LatestAsOfUtc);
    }

    [Fact]
    public void ParseUsageJson_IgnoresAllocationUsageToAvoidDoubleCount()
    {
        const string json = """
        {
          "timeSeries": [
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/rate/net_usage",
                          "labels": { "quota_metric": "youtube.googleapis.com/queries", "limit_name": "Queries per day" } },
              "resource": { "labels": { "service": "youtube.googleapis.com" } },
              "points": [ { "interval": { "endTime": "2026-11-22T08:01:00Z" }, "value": { "int64Value": "10" } } ]
            },
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/allocation/usage",
                          "labels": { "quota_metric": "youtube.googleapis.com/queries", "limit_name": "Queries per day" } },
              "resource": { "labels": { "service": "youtube.googleapis.com" } },
              "points": [ { "interval": { "endTime": "2026-11-22T08:01:00Z" }, "value": { "int64Value": "30" } } ]
            }
          ]
        }
        """;

        var result = GoogleQuotaApi.ParseUsageJson(json);
        Assert.Equal(10, Assert.Single(result.Samples).Units);
    }

    [Fact]
    public void ParseUsageJson_OnlySumsPointsInsidePacificWindow()
    {
        const string json = """
        {
          "timeSeries": [
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/rate/net_usage",
                          "labels": { "quota_metric": "youtube.googleapis.com/queries", "limit_name": "Queries per day" } },
              "resource": { "labels": { "service": "youtube.googleapis.com" } },
              "points": [
                { "interval": { "startTime": "2026-11-22T07:59:00Z", "endTime": "2026-11-22T08:00:00Z" }, "value": { "int64Value": "100" } },
                { "interval": { "startTime": "2026-11-22T08:00:00Z", "endTime": "2026-11-22T08:01:00Z" }, "value": { "int64Value": "7" } }
              ]
            }
          ]
        }
        """;

        var result = GoogleQuotaApi.ParseUsageJson(
            json, windowStartUtc: DateTimeOffset.Parse("2026-11-22T08:00:00Z"),
            windowEndUtc: DateTimeOffset.Parse("2026-11-23T08:00:00Z"));
        Assert.Equal(7, Assert.Single(result.Samples).Units);
    }

    [Fact]
    public void ParseServiceUsageLimits_UsesEffectiveProjectBucketOnly()
    {
        const string json = """
        {
          "metrics": [
            {
              "metric": "youtube.googleapis.com/queries",
              "displayName": "Queries",
              "consumerQuotaLimits": [
                { "unit": "1/d/{project}", "name": "projects/p/services/youtube.googleapis.com/consumerQuotaMetrics/youtube.googleapis.com%2Fqueries/limits/%2Fproject",
                  "quotaBuckets": [ { "effectiveLimit": "20000", "defaultLimit": "10000" } ] },
                { "unit": "1/min/{project}", "name": "projects/p/services/youtube.googleapis.com/consumerQuotaMetrics/youtube.googleapis.com%2Fqueries/limits/%2Fproject%2Fmin",
                  "quotaBuckets": [ { "effectiveLimit": "600", "defaultLimit": "600" } ] }
              ]
            },
            {
              "metric": "youtube.googleapis.com/search_list",
              "displayName": "Search Queries",
              "consumerQuotaLimits": [
                { "unit": "1/d/{project}", "name": "projects/p/services/youtube.googleapis.com/consumerQuotaMetrics/youtube.googleapis.com%2Fsearch_list/limits/%2Fproject",
                  "quotaBuckets": [ { "effectiveLimit": "1000", "defaultLimit": "100" } ] }
              ]
            },
            {
              "metric": "youtube.googleapis.com/video_insert",
              "displayName": "Video Uploads",
              "consumerQuotaLimits": [
                { "unit": "1/d/{project}", "name": "projects/p/services/youtube.googleapis.com/consumerQuotaMetrics/youtube.googleapis.com%2Fvideo_insert/limits/%2Fproject",
                  "quotaBuckets": [ { "effectiveLimit": null, "defaultLimit": "100" } ] }
              ]
            }
          ]
        }
        """;

        var (limits, next) = GoogleQuotaApi.ParseServiceUsageLimitsPage(json);
        Assert.Null(next);
        Assert.Equal(3, limits.Count);
        Assert.Equal(20000, limits.Single(l => l.QuotaMetric == PrimaryMetric).Limit);
        Assert.Equal(1000, limits.Single(l => l.QuotaMetric == SearchMetric).Limit);
        Assert.Equal(100, limits.Single(l => l.QuotaMetric == VideoMetric).Limit);
        Assert.All(limits, l => Assert.Equal("service-usage", l.Source));
        Assert.All(limits, l => Assert.DoesNotContain("min", l.Unit));
    }

    [Fact]
    public void ParseServiceUsageLimits_SkipsAmbiguousScopedBuckets()
    {
        const string json = """
        {
          "metrics": [
            {
              "metric": "youtube.googleapis.com/other_daily",
              "displayName": "Other",
              "consumerQuotaLimits": [
                { "unit": "1/d/{project}", "name": "projects/p/services/youtube.googleapis.com/consumerQuotaMetrics/youtube.googleapis.com%2Fother_daily/limits/%2Fproject",
                  "quotaBuckets": [
                    { "dimensions": { "region": "us" }, "effectiveLimit": "100" },
                    { "dimensions": { "region": "eu" }, "effectiveLimit": "200" }
                  ] }
              ]
            }
          ]
        }
        """;

        var (limits, _) = GoogleQuotaApi.ParseServiceUsageLimitsPage(json);
        Assert.Empty(limits);
    }

    [Fact]
    public void ParseMonitoringLimits_SkipsPerMinuteUserAndUnknownBuckets()
    {
        const string json = """
        {
          "timeSeries": [
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/limit",
                          "labels": { "quota_metric": "youtube.googleapis.com/queries", "limit_name": "Queries per day" } },
              "resource": { "labels": { "service": "youtube.googleapis.com" } },
              "points": [ { "interval": { "endTime": "2026-11-22T00:00:00Z" }, "value": { "int64Value": "10000" } } ]
            },
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/limit",
                          "labels": { "quota_metric": "youtube.googleapis.com/search_list", "limit_name": "Search Queries per minute" } },
              "resource": { "labels": { "service": "youtube.googleapis.com" } },
              "points": [ { "interval": { "endTime": "2026-11-22T00:00:00Z" }, "value": { "int64Value": "100" } } ]
            },
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/limit",
                          "labels": { "quota_metric": "youtube.googleapis.com/video_insert", "limit_name": "Video Uploads per day per user" } },
              "resource": { "labels": { "service": "youtube.googleapis.com" } },
              "points": [ { "interval": { "endTime": "2026-11-22T00:00:00Z" }, "value": { "int64Value": "10" } } ]
            },
            {
              "metric": { "type": "serviceruntime.googleapis.com/quota/limit",
                          "labels": { "quota_metric": "youtube.googleapis.com/unknown", "limit_name": "unknown" } },
              "resource": { "labels": { "service": "youtube.googleapis.com" } },
              "points": [ { "interval": { "endTime": "2026-11-22T00:00:00Z" }, "value": { "int64Value": "7" } } ]
            }
          ]
        }
        """;

        var limits = GoogleQuotaApi.ParseMonitoringLimits(json);
        var limit = Assert.Single(limits);
        Assert.Equal(PrimaryMetric, limit.QuotaMetric);
        Assert.Equal(10000, limit.Limit);
        Assert.Equal("google-cloud-monitoring", limit.Source);
    }

    [Fact]
    public void Compose_ComputesPercentAndAllowsOver100()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var usage = Usage(
            Sample(PrimaryMetric, 12000, PrimaryLimitName),
            Sample(SearchMetric, 50, SearchLimitName),
            Sample(VideoMetric, 150, VideoLimitName));
        var limits = Limits(
            Limit(PrimaryMetric, "Queries", "/project", 10000),
            Limit(SearchMetric, "Search Queries", "/project", 100),
            Limit(VideoMetric, "Video Uploads", "/project", 100));

        var snapshot = YouTubeQuotaService.Compose("p", Now, day, usage, limits, null, 10);
        Assert.Equal(YouTubeQuotaState.Ok, snapshot.State);
        Assert.Equal(3, snapshot.Buckets.Count);
        var primary = snapshot.Buckets.Single(b => b.IsPrimary);
        Assert.Equal(PrimaryMetric, primary.QuotaMetric);
        Assert.Equal(120.0, primary.PercentUsed);
        Assert.Equal(0, primary.RemainingUnits);
        Assert.Equal(150.0, snapshot.Buckets.Single(b => b.QuotaMetric == VideoMetric).PercentUsed);
        Assert.False(snapshot.Partial);
        Assert.Equal(Now, snapshot.AsOfUtc);
    }

    [Fact]
    public void Compose_DoesNotZeroPrimaryWhenOnlySearchObserved()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var usage = Usage(
            Sample(SearchMetric, 5, SearchLimitName),
            observed: new[] { Observed(SearchMetric, SearchLimitName) });
        var limits = Limits(
            Limit(PrimaryMetric, "Queries", "/project", 10000),
            Limit(SearchMetric, "Search Queries", "/project", 100));

        var snapshot = YouTubeQuotaService.Compose("p", Now, day, usage, limits, null, 10);

        Assert.Equal(YouTubeQuotaState.Unavailable, snapshot.State);
        var primary = snapshot.Buckets.Single(b => b.IsPrimary);
        Assert.Equal(PrimaryMetric, primary.QuotaMetric);
        Assert.Null(primary.UsedUnits);
        Assert.Null(primary.PercentUsed);
        Assert.NotNull(snapshot.Reason);
        Assert.Equal(5, snapshot.Buckets.Single(b => b.QuotaMetric == SearchMetric).UsedUnits);
    }

    [Fact]
    public void Compose_TreatsAbsentBucketAsZeroOnlyWithItsOwnEvidence()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var usage = Usage(
            Sample(PrimaryMetric, 20, PrimaryLimitName),
            observed: new[] { Observed(SearchMetric, SearchLimitName) });
        var limits = Limits(
            Limit(PrimaryMetric, "Queries", "/project", 10000),
            Limit(SearchMetric, "Search Queries", "/project", 100));

        var snapshot = YouTubeQuotaService.Compose("p", Now, day, usage, limits, null, 10);

        Assert.Equal(YouTubeQuotaState.Ok, snapshot.State);
        var search = snapshot.Buckets.Single(b => b.QuotaMetric == SearchMetric);
        Assert.Equal(0, search.UsedUnits);
        Assert.Equal(0.0, search.PercentUsed);
        Assert.NotNull(snapshot.Buckets.Single(b => b.QuotaMetric == PrimaryMetric).UsedUnits);
    }

    [Fact]
    public void Compose_NoEvidenceForAbsentBucketStaysNull()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var usage = Usage(
            Sample(PrimaryMetric, 20, PrimaryLimitName),
            observed: new[] { Observed(PrimaryMetric, PrimaryLimitName) });
        var limits = Limits(
            Limit(PrimaryMetric, "Queries", "/project", 10000),
            Limit(SearchMetric, "Search Queries", "/project", 100));

        var snapshot = YouTubeQuotaService.Compose("p", Now, day, usage, limits, null, 10);

        var search = snapshot.Buckets.Single(b => b.QuotaMetric == SearchMetric);
        Assert.Null(search.UsedUnits);
        Assert.Null(search.PercentUsed);
        Assert.True(snapshot.Partial);
    }

    [Fact]
    public void Compose_UnidentifiedPrimaryIsUnavailableEvenIfOtherBucketsComplete()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var usage = Usage(
            Sample(SearchMetric, 5, SearchLimitName),
            Sample(VideoMetric, 1, VideoLimitName));
        var limits = Limits(
            Limit(SearchMetric, "Search Queries", "/project", 100),
            Limit(VideoMetric, "Video Uploads", "/project", 100));

        var snapshot = YouTubeQuotaService.Compose("p", Now, day, usage, limits, null, 10);

        Assert.Equal(YouTubeQuotaState.Unavailable, snapshot.State);
        Assert.DoesNotContain(snapshot.Buckets, b => b.IsPrimary);
        Assert.Contains("did not identify", snapshot.Reason);
    }

    [Fact]
    public void Compose_AmbiguousPrimaryCandidatesStayUnavailable()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var usage = Usage(
            Sample("youtube.googleapis.com/queries", 10, "Queries per day"),
            Sample("youtube.googleapis.com/default", 20, "Default Queries per day"));
        var limits = Limits(
            Limit("youtube.googleapis.com/queries", "Queries", "/project", 10000),
            Limit("youtube.googleapis.com/default", "Queries", "/project", 10000));

        var snapshot = YouTubeQuotaService.Compose("p", Now, day, usage, limits, null, 10);

        Assert.Equal(YouTubeQuotaState.Unavailable, snapshot.State);
        Assert.DoesNotContain(snapshot.Buckets, b => b.IsPrimary);
        Assert.Contains("more than one", snapshot.Reason);
    }

    [Fact]
    public void Compose_MissingLimitIsUnavailableAndNeverFakePercent()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var usage = Usage(Sample(PrimaryMetric, 20, PrimaryLimitName));
        var limits = new GoogleQuotaLimitsResult(Array.Empty<GoogleQuotaLimit>(), null);

        var snapshot = YouTubeQuotaService.Compose("p", Now, day, usage, limits, null, 10);
        Assert.Equal(YouTubeQuotaState.Unavailable, snapshot.State);
        var primary = Assert.Single(snapshot.Buckets);
        Assert.True(primary.IsPrimary);
        Assert.Equal(20, primary.UsedUnits);
        Assert.Null(primary.LimitUnits);
        Assert.Null(primary.PercentUsed);
        Assert.True(snapshot.Partial);
        Assert.NotNull(snapshot.Error);
        Assert.NotNull(snapshot.Instructions);
    }

    [Fact]
    public void Compose_StaleWhenAsOfExceedsThreshold()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var old = Now.AddMinutes(-30);
        var usage = Usage(Sample(PrimaryMetric, 20, PrimaryLimitName, old));
        var limits = Limits(Limit(PrimaryMetric, "Queries", "/project", 10000));

        var snapshot = YouTubeQuotaService.Compose("p", Now, day, usage, limits, null, 10);
        Assert.Equal(YouTubeQuotaState.Stale, snapshot.State);
        Assert.Equal("stale", Assert.Single(snapshot.Buckets).Status);
    }

    [Fact]
    public async Task Service_MissingProject_ReturnsMissingConfigWithoutCallingGoogle()
    {
        var time = new MutableTimeProvider(Now);
        var api = new FakeQuotaApi
        {
            Usage = _ => throw new InvalidOperationException("must not call Google"),
            Limits = new GoogleQuotaLimitsResult(Array.Empty<GoogleQuotaLimit>(), null),
        };
        var service = NewService(time, api, new FakeTokenProvider(
            new GoogleQuotaTokenResult(null, null, "Project ID is not configured.", true)));
        var snapshot = await service.GetAsync(forceRefresh: true);
        Assert.Equal(YouTubeQuotaState.MissingConfig, snapshot.State);
        Assert.Equal(0, api.UsageCalls);
        Assert.Equal(0, api.LimitCalls);
    }

    [Fact]
    public async Task Service_CachesSuccessfulSnapshotWithinTtl()
    {
        var time = new MutableTimeProvider(Now);
        var api = new FakeQuotaApi
        {
            Usage = _ => Usage(Sample(PrimaryMetric, 10)),
            Limits = new GoogleQuotaLimitsResult(new[]
            {
                Limit(PrimaryMetric, "Queries", null, 10000),
            }, null),
        };
        var service = NewService(time, api, new FakeTokenProvider(
            new GoogleQuotaTokenResult("token", "p", null, false)));

        var first = await service.GetAsync(forceRefresh: true);
        var second = await service.GetAsync(forceRefresh: false);
        Assert.Equal(YouTubeQuotaState.Ok, first.State);
        Assert.Equal(YouTubeQuotaState.Ok, second.State);
        Assert.Equal(1, api.UsageCalls);
        Assert.Equal(1, api.LimitCalls);
    }

    [Fact]
    public async Task Service_NoUsageEver_ReturnsUnavailableNotZero()
    {
        var time = new MutableTimeProvider(Now);
        var api = new FakeQuotaApi
        {
            Usage = _ => new GoogleQuotaUsageResult(
                Array.Empty<GoogleQuotaUsageSample>(), false, null, null,
                Array.Empty<GoogleQuotaObservedSeries>()),
            Limits = new GoogleQuotaLimitsResult(new[]
            {
                Limit(PrimaryMetric, "Queries", null, 10000),
            }, null),
        };
        var service = NewService(time, api, new FakeTokenProvider(
            new GoogleQuotaTokenResult("token", "p", null, false)));

        var snapshot = await service.GetAsync(forceRefresh: true);
        Assert.Equal(YouTubeQuotaState.Unavailable, snapshot.State);
        var bucket = Assert.Single(snapshot.Buckets);
        Assert.True(bucket.IsPrimary);
        Assert.Null(bucket.UsedUnits);
        Assert.Contains("no YouTube Data API consumer quota usage series", snapshot.Error);
        Assert.Equal(2, api.UsageCalls);
    }

    [Fact]
    public async Task Service_CurrentNoUsageButPriorSeries_TreatsTodayAsZero()
    {
        var time = new MutableTimeProvider(Now);
        var api = new FakeQuotaApi
        {
            Usage = start => start < Now.AddDays(-1)
                ? new GoogleQuotaUsageResult(new[]
                {
                    Sample(PrimaryMetric, 5, PrimaryLimitName, Now.AddDays(-2)),
                }, true, Now.AddDays(-2), null, new[] { Observed(PrimaryMetric, PrimaryLimitName) })
                : new GoogleQuotaUsageResult(
                    Array.Empty<GoogleQuotaUsageSample>(), false, null, null,
                    Array.Empty<GoogleQuotaObservedSeries>()),
            Limits = new GoogleQuotaLimitsResult(new[]
            {
                Limit(PrimaryMetric, "Queries", null, 10000),
            }, null),
        };
        var service = NewService(time, api, new FakeTokenProvider(
            new GoogleQuotaTokenResult("token", "p", null, false)));

        var snapshot = await service.GetAsync(forceRefresh: true);
        Assert.Equal(YouTubeQuotaState.Ok, snapshot.State);
        var bucket = Assert.Single(snapshot.Buckets);
        Assert.Equal(0, bucket.UsedUnits);
        Assert.Equal(10000, bucket.LimitUnits);
        Assert.Equal(0.0, bucket.PercentUsed);
        Assert.Equal(2, api.UsageCalls);
    }

    [Fact]
    public async Task Service_OnlySearchObserved_DoesNotZeroPrimary()
    {
        var time = new MutableTimeProvider(Now);
        var api = new FakeQuotaApi
        {
            Usage = start => start < Now.AddDays(-1)
                ? new GoogleQuotaUsageResult(
                    Array.Empty<GoogleQuotaUsageSample>(), false, null, null,
                    Array.Empty<GoogleQuotaObservedSeries>())
                : Usage(Sample(SearchMetric, 5, SearchLimitName),
                    new[] { Observed(SearchMetric, SearchLimitName) }),
            Limits = new GoogleQuotaLimitsResult(new[]
            {
                Limit(PrimaryMetric, "Queries", null, 10000),
                Limit(SearchMetric, "Search Queries", null, 100),
            }, null),
        };
        var service = NewService(time, api, new FakeTokenProvider(
            new GoogleQuotaTokenResult("token", "p", null, false)));

        var snapshot = await service.GetAsync(forceRefresh: true);
        Assert.Equal(YouTubeQuotaState.Unavailable, snapshot.State);
        var primary = snapshot.Buckets.Single(b => b.QuotaMetric == PrimaryMetric);
        Assert.True(primary.IsPrimary);
        Assert.Null(primary.UsedUnits);
        Assert.Equal(2, api.UsageCalls);
    }

    [Fact]
    public async Task Service_ProviderBillingFailure_IsNotReportedAsNoSeries()
    {
        var time = new MutableTimeProvider(Now);
        var failure = GoogleQuotaApi.BuildFailure(GoogleQuotaErrorCategory.BillingRequired, 403);
        var api = new FakeQuotaApi
        {
            Usage = _ => new GoogleQuotaUsageResult(
                Array.Empty<GoogleQuotaUsageSample>(), false, null, failure.Message,
                Array.Empty<GoogleQuotaObservedSeries>(), failure),
            Limits = new GoogleQuotaLimitsResult(new[]
            {
                Limit(PrimaryMetric, "Queries", null, 10000),
            }, failure.Message, failure),
        };
        var service = NewService(time, api, new FakeTokenProvider(
            new GoogleQuotaTokenResult("token", "p", null, false)));

        var snapshot = await service.GetAsync(forceRefresh: true);

        Assert.Equal(YouTubeQuotaState.Unavailable, snapshot.State);
        Assert.Equal("billing-required", snapshot.ErrorCategory);
        Assert.Equal(403, snapshot.ProviderHttpStatus);
        Assert.Empty(snapshot.Buckets);
        Assert.Contains("billing", snapshot.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no YouTube Data API consumer quota usage series",
            snapshot.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, api.UsageCalls);
    }

    [Fact]
    public async Task Service_NoConfiguredProject_IgnoresTokenProjectAndNeverCallsGoogle()
    {
        var time = new MutableTimeProvider(Now);
        var api = new FakeQuotaApi
        {
            Usage = _ => throw new InvalidOperationException("must not call Google"),
            Limits = new GoogleQuotaLimitsResult(Array.Empty<GoogleQuotaLimit>(), null),
        };
        var service = NewService(time, api, new FakeTokenProvider(
            new GoogleQuotaTokenResult("token", "dark-pipe-441313-j9", null, false)), projectId: null);

        var snapshot = await service.GetAsync(forceRefresh: true);

        Assert.Equal(YouTubeQuotaState.MissingConfig, snapshot.State);
        Assert.Equal("project-unverified", snapshot.ErrorCategory);
        Assert.Null(snapshot.ProjectId);
        Assert.Empty(snapshot.Buckets);
        Assert.Equal(0, api.UsageCalls);
        Assert.Equal(0, api.LimitCalls);
    }

    [Fact]
    public void DtoMapper_UsesLowercaseContractStatuses()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var snapshot = YouTubeQuotaService.ComposeMissingConfig("p", Now, day, "not configured");
        var dto = UWatchTube.Api.Dtos.YouTubeQuotaDtoMapper.ToDto(snapshot);
        Assert.Equal("missing-config", dto.Status);
        Assert.Equal("google-cloud-monitoring", dto.Source);
        Assert.NotNull(dto.Instructions);
        Assert.DoesNotContain("Bearer", dto.Instructions, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingConfig_ReportsNoNumbersAndNeverLooksConnected()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var snapshot = YouTubeQuotaService.ComposeMissingConfig(
            null, Now, day, "Google Cloud project ID is not configured.");

        Assert.Equal(YouTubeQuotaState.MissingConfig, snapshot.State);
        Assert.Empty(snapshot.Buckets);
        Assert.Null(snapshot.Projection);
        Assert.Contains("not configured", snapshot.Error, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(snapshot.Instructions);

        var dto = UWatchTube.Api.Dtos.YouTubeQuotaDtoMapper.ToDto(snapshot);
        Assert.Equal("missing-config", dto.Status);
        Assert.Empty(dto.Buckets);
        Assert.Null(dto.Projection);
    }

    [Fact]
    public void UnavailableRuntimeFailure_IsDistinctFromMissingConfig()
    {
        var day = PacificQuotaDay.ForInstant(Now);
        var snapshot = YouTubeQuotaService.ComposeUnavailable(
            "p", Now, day, "Google quota refresh timed out.");

        Assert.Equal(YouTubeQuotaState.Unavailable, snapshot.State);
        Assert.NotEqual(YouTubeQuotaState.MissingConfig, snapshot.State);
        Assert.True(snapshot.Partial);
        Assert.Empty(snapshot.Buckets);
        Assert.Null(snapshot.Projection);
        Assert.Contains("timed out", snapshot.Error, StringComparison.OrdinalIgnoreCase);

        var dto = UWatchTube.Api.Dtos.YouTubeQuotaDtoMapper.ToDto(snapshot);
        Assert.Equal("unavailable", dto.Status);
        Assert.Empty(dto.Buckets);
        Assert.DoesNotContain("AIza", dto.Instructions ?? string.Empty, StringComparison.Ordinal);
    }

    private static GoogleQuotaUsageSample Sample(
        string metric, long units, string? limitName = null, DateTimeOffset? asOf = null)
        => new(metric, units, asOf ?? Now, GoogleQuotaApi.RateUsageMetric, limitName);

    private static GoogleQuotaObservedSeries Observed(string metric, string? limitName)
        => new(metric, limitName, GoogleQuotaApi.RateUsageMetric);

    private static GoogleQuotaLimit Limit(
        string metric, string? displayName, string? limitName, long limit)
        => new(metric, displayName, limitName, "1/d/{project}", limit, "service-usage", null);

    private static GoogleQuotaLimitsResult Limits(params GoogleQuotaLimit[] limits)
        => new(limits, null);

    private static GoogleQuotaUsageResult Usage(
        params GoogleQuotaUsageSample[] samples)
        => Usage(samples, samples.Select(s => new GoogleQuotaObservedSeries(
            s.QuotaMetric, s.LimitName, s.MetricType)).ToArray());

    private static GoogleQuotaUsageResult Usage(
        GoogleQuotaUsageSample sample, IReadOnlyList<GoogleQuotaObservedSeries> observed)
        => Usage(new[] { sample }, observed);

    private static GoogleQuotaUsageResult Usage(
        IReadOnlyList<GoogleQuotaUsageSample> samples,
        IReadOnlyList<GoogleQuotaObservedSeries>? observed = null)
        => new(samples, samples.Count > 0,
            samples.Count > 0 ? samples.Max(s => s.AsOfUtc) : null,
            null,
            observed ?? samples.Select(s => new GoogleQuotaObservedSeries(
                s.QuotaMetric, s.LimitName, s.MetricType)).ToArray());

    private static YouTubeQuotaService NewService(
        TimeProvider time, IGoogleQuotaApi api, IGoogleQuotaTokenProvider tokens,
        string? projectId = "p")
    {
        var options = Options.Create(new UWatchTubeOptions
        {
            GoogleCloudProjectId = projectId ?? string.Empty,
            YouTubeQuotaCacheSeconds = 60,
            YouTubeQuotaStaleMinutes = 10,
            YouTubeQuotaRefreshMinutes = 5,
        });
        return new YouTubeQuotaService(options, tokens, api, NullLogger<YouTubeQuotaService>.Instance, time);
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public MutableTimeProvider(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeTokenProvider : IGoogleQuotaTokenProvider
    {
        private readonly GoogleQuotaTokenResult _result;
        public FakeTokenProvider(GoogleQuotaTokenResult result) => _result = result;
        public Task<GoogleQuotaTokenResult> GetAsync(CancellationToken ct = default) => Task.FromResult(_result);
    }

    private sealed class FakeQuotaApi : IGoogleQuotaApi
    {
        public required Func<DateTimeOffset, GoogleQuotaUsageResult> Usage { get; init; }
        public required GoogleQuotaLimitsResult Limits { get; init; }
        public int UsageCalls { get; private set; }
        public int LimitCalls { get; private set; }

        public Task<GoogleQuotaUsageResult> QueryUsageAsync(
            string projectId, string accessToken, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct = default)
        {
            UsageCalls++;
            return Task.FromResult(Usage(startUtc));
        }

        public Task<GoogleQuotaLimitsResult> QueryLimitsAsync(
            string projectId, string accessToken, CancellationToken ct = default)
        {
            LimitCalls++;
            return Task.FromResult(Limits);
        }
    }
}
