namespace UWatchTube.Infrastructure.Quota;

/// <summary>Google's YouTube Data API quota day boundary. Google resets daily
/// quotas at midnight Pacific Time, including DST transitions.</summary>
public sealed record QuotaDayWindow(
    DateOnly LocalDate,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    DateTimeOffset ResetAtPt,
    DateTimeOffset ResetAtSgt)
{
    public TimeSpan Length => EndUtc - StartUtc;
}

public sealed record QuotaMonthWindow(
    DateOnly FirstLocalDate,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc);

public static class PacificQuotaDay
{
    private static readonly Lazy<TimeZoneInfo> PacificLazy =
        new(() => Resolve("America/Los_Angeles", "Pacific Standard Time"));

    private static readonly Lazy<TimeZoneInfo> SingaporeLazy =
        new(() => Resolve("Asia/Singapore", "Singapore Standard Time"));

    public static TimeZoneInfo Pacific => PacificLazy.Value;
    public static TimeZoneInfo Singapore => SingaporeLazy.Value;

    public static QuotaDayWindow ForInstant(DateTimeOffset instant)
    {
        var local = TimeZoneInfo.ConvertTime(instant, Pacific);
        var date = DateOnly.FromDateTime(local.DateTime);
        var startLocal = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        var endLocal = startLocal.AddDays(1);
        var startUtc = ToUtc(startLocal);
        var endUtc = ToUtc(endLocal);
        return new QuotaDayWindow(
            date,
            startUtc,
            endUtc,
            TimeZoneInfo.ConvertTime(endUtc, Pacific),
            TimeZoneInfo.ConvertTime(endUtc, Singapore));
    }

    public static DateTimeOffset ToUtc(DateTime localPacific)
    {
        var unspecified = DateTime.SpecifyKind(localPacific, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, Pacific), TimeSpan.Zero);
    }

    public static QuotaMonthWindow ForMonth(DateTimeOffset instant)
    {
        var local = TimeZoneInfo.ConvertTime(instant, Pacific);
        var first = new DateOnly(local.Year, local.Month, 1);
        var next = first.AddMonths(1);
        var startLocal = DateTime.SpecifyKind(first.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        var endLocal = DateTime.SpecifyKind(next.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        return new QuotaMonthWindow(first, ToUtc(startLocal), ToUtc(endLocal));
    }

    public static string FormatPt(DateTimeOffset instant)
    {
        var local = TimeZoneInfo.ConvertTime(instant, Pacific);
        var label = Pacific.IsDaylightSavingTime(local) ? "PDT" : "PST";
        return $"{local:yyyy-MM-dd HH:mm} {label}";
    }

    public static string FormatSgt(DateTimeOffset instant)
        => $"{TimeZoneInfo.ConvertTime(instant, Singapore):yyyy-MM-dd HH:mm} SGT";

    private static TimeZoneInfo Resolve(params string[] ids)
    {
        foreach (var id in ids)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        // Fallback only; should not be used on macOS/Linux or modern Windows.
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone(
            "PacificFallback",
            TimeSpan.FromHours(-8),
            "Pacific Time (fallback)",
            "Pacific Standard Time",
            "Pacific Daylight Time",
            new[] { rule });
    }
}
