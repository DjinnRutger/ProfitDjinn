using ProfitDjinn.Core.Rules;

namespace ProfitDjinn.Core.Model;

/// <summary>2.13. The two states of an invoice waiting for approval.</summary>
public static class PendingStatus
{
    public const string Pending = "pending";
    /// <summary>Kept in the queue but left out of Approve Selected until released.</summary>
    public const string Held = "held";
}

/// <summary>
/// 2.13. An invoice a schedule that requires approval made for one of its dates. It is not an
/// invoice yet: it has no number, is in no report, list or total, and Stripe never sees it.
/// Approving it creates the real invoice; cancelling it drops that date.
/// </summary>
public sealed class PendingInvoice
{
    public long Id { get; set; }
    public long RecurringId { get; set; }

    /// <summary>The schedule's date this was made for. Fixed: it is the date the schedule used up.</summary>
    public DateOnly Date { get; set; }

    /// <summary>The date the invoice will carry. Starts as <see cref="Date"/>; can be changed in the queue.</summary>
    public DateOnly InvoiceDate { get; set; }
    public long CustomerId { get; set; }
    public string? Notes { get; set; } = "";
    public string? Term1 { get; set; } = "";
    public string? Term2 { get; set; } = "";
    public string Status { get; set; } = PendingStatus.Pending;
    public string? CreatedAt { get; set; }

    public List<PendingInvoiceLine> Lines { get; set; } = new();
    public Customer? Customer { get; set; }

    public bool IsHeld => Status == PendingStatus.Held;
    public double Total => PyMath.Sum(Lines, l => l.Amount);
}

/// <summary>2.13. A line of a pending invoice: what will become an invoice line.</summary>
public sealed class PendingInvoiceLine
{
    public long Id { get; set; }
    public long PendingId { get; set; }
    public int Position { get; set; }
    public string Description { get; set; } = "";
    public double Quantity { get; set; } = 1.0;
    public double Amount { get; set; }
    public DateOnly? ServiceStart { get; set; }
    public DateOnly? ServiceEnd { get; set; }

    /// <summary>
    /// 2.14. A metered line: the meter and month ("yyyy-MM") it bills. Until approval it shows the
    /// meter's current values for that month, unless <see cref="Edited"/> (changed in the queue).
    /// </summary>
    public long? MeterId { get; set; }
    public string? MeterPeriod { get; set; }
    public bool Edited { get; set; }

    /// <summary>Filled on load for metered lines.</summary>
    public string? MeterName { get; set; }
    public bool IsMetered => MeterId is not null;

    /// <summary>A metered line that still follows its meter.</summary>
    public bool FollowsMeter => IsMetered && !Edited;

    /// <summary>Filled on load for metered lines: the meter's rate for the month.</summary>
    public double? MeterUnitPrice { get; set; }

    /// <summary>
    /// A metered line that follows its meter shows the meter's rate, so a month at quantity 0 shows
    /// $0.02, not $0.00, and typing a quantity in the form bills at that rate.
    /// </summary>
    public double UnitPrice => FollowsMeter && MeterUnitPrice is { } mp ? mp
        : Quantity != 0 ? Amount / Quantity
        : IsMetered && MeterUnitPrice is { } fallback ? fallback
        : Amount;
}
