namespace ProfitDjinn.Core.Rules;

/// <summary>
/// 2.15 (review round 2, requests 3 and 5). Whole-month service dates: a service item's default
/// ("current" = the month of the invoice, "previous" = the month before, in arrears) and the line's
/// This Month / Last Month buttons. The anchor is the invoice's date, as a meter's month is
/// (<see cref="MeterMonth.For"/>); forms pass today while their date box is blank.
/// </summary>
public static class ServiceMonth
{
    public const string None = "";
    public const string Current = "current";
    public const string Previous = "previous";

    public static bool IsValid(string? mode) => mode is None or Current or Previous;

    /// <summary>The first and last day of the anchor's month, moved by <paramref name="monthsBack"/> months.</summary>
    public static (DateOnly Start, DateOnly End) Month(DateOnly anchor, int monthsBack = 0)
    {
        string period = MeterMonth.For(anchor.AddMonths(-monthsBack), previous: false);
        return (MeterMonth.First(period), MeterMonth.Last(period));
    }

    /// <summary>The service dates an item's default gives on an invoice dated <paramref name="anchor"/>; null for none.</summary>
    public static (DateOnly Start, DateOnly End)? Range(string? mode, DateOnly anchor) => mode switch
    {
        Current => Month(anchor),
        Previous => Month(anchor, 1),
        _ => null,
    };

    public static string Label(string? mode) => mode switch
    {
        Current => "Current month",
        Previous => "Last month (in arrears)",
        _ => "None",
    };
}
