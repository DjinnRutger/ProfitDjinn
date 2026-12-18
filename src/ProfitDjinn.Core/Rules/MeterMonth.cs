using System.Globalization;

namespace ProfitDjinn.Core.Rules;

/// <summary>2.14. Meter months are calendar months, written "yyyy-MM".</summary>
public static class MeterMonth
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Of(DateOnly d) => d.ToString("yyyy-MM", Inv);

    /// <summary>The month a meter bills on an invoice for <paramref name="scheduleDate"/>: that month, or the one before.</summary>
    public static string For(DateOnly scheduleDate, bool previous) => Of(previous ? scheduleDate.AddMonths(-1) : scheduleDate);

    public static bool IsValid(string? period) =>
        period is { Length: 7 } && DateOnly.TryParseExact(period + "-01", "yyyy-MM-dd", Inv, DateTimeStyles.None, out _);

    public static DateOnly First(string period) => DateOnly.ParseExact(period + "-01", "yyyy-MM-dd", Inv);

    public static DateOnly Last(string period) => First(period).AddMonths(1).AddDays(-1);

    public static string Shift(string period, int months) => Of(First(period).AddMonths(months));

    /// <summary>"Dec 2026".</summary>
    public static string Label(string period) => First(period).ToString("MMM yyyy", Inv);

    /// <summary>"December 2026".</summary>
    public static string LongLabel(string period) => First(period).ToString("MMMM yyyy", Inv);
}
