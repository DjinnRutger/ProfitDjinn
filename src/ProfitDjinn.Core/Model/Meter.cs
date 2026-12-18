using ProfitDjinn.Core.Rules;

namespace ProfitDjinn.Core.Model;

/// <summary>2.14. Which month a meter bills on an invoice dated in a given month.</summary>
public static class MeterBills
{
    /// <summary>The invoice's own month: billed in advance.</summary>
    public const string Current = "current";

    /// <summary>The month before the invoice: usage billed in arrears.</summary>
    public const string Previous = "previous";

    public static bool IsValid(string? b) => b is Current or Previous;

    public static string Label(string? b) => b == Previous ? "Previous month" : "Current month";
}

/// <summary>
/// 2.14. A usage meter for one customer (AI usage, SMS, infrastructure...): a default quantity and
/// unit price, which any month can override. A metered line on a recurring invoice bills it.
/// </summary>
public sealed class CustomerMeter
{
    public long Id { get; set; }
    public long CustomerId { get; set; }

    /// <summary>The service item it was made from, if any. Its description and price were copied; null once the item is deleted.</summary>
    public long? ServiceItemId { get; set; }
    public string Description { get; set; } = "";
    public double DefaultQuantity { get; set; }
    public double DefaultUnitPrice { get; set; }
    public string Bills { get; set; } = MeterBills.Current;
    public bool IsActive { get; set; } = true;
    public string? CreatedAt { get; set; }

    public Customer? Customer { get; set; }

    public double DefaultAmount => PyMath.Round(DefaultQuantity * DefaultUnitPrice, 2);
}

/// <summary>
/// 2.14. One meter's month (meter_periods): the overrides typed for it (null = the default), and
/// once billed, the invoice and the values billed. Unique per meter and month, so a month is
/// never billed twice. <see cref="PendingId"/> is set while an invoice waiting for approval holds it.
/// </summary>
public sealed class MeterPeriodRow
{
    public long Id { get; set; }
    public long MeterId { get; set; }
    public string Period { get; set; } = "";
    public double? Quantity { get; set; }
    public double? UnitPrice { get; set; }
    public double? Total { get; set; }
    public double? BilledQuantity { get; set; }
    public double? BilledAmount { get; set; }
    public long? InvoiceId { get; set; }
    public long? PendingId { get; set; }
    public string? BilledAt { get; set; }
}

/// <summary>
/// 2.14. A meter's values for one month: the overrides if any, otherwise the defaults; once
/// billed, exactly what was billed (later edits to the defaults do not change it).
/// </summary>
public sealed record MeterValue(
    CustomerMeter Meter,
    string Period,
    double Quantity,
    double Amount,
    bool Changed,
    long? InvoiceId,
    string? InvoiceNumber,
    long? PendingId)
{
    /// <summary>The values typed for this month (null = the default), for the form that edits them.</summary>
    public double? SetQuantity { get; init; }
    public double? SetUnitPrice { get; init; }
    public double? SetTotal { get; init; }

    /// <summary>The rate for the month (set by MeterService; a set total divided by the quantity).</summary>
    public double UnitPrice { get; init; }
    public bool Billed => InvoiceId is not null;
    public bool Waiting => PendingId is not null && InvoiceId is null;
}
