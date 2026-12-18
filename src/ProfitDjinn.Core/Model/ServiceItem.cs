namespace ProfitDjinn.Core.Model;

/// <summary>A reusable price-list entry. Quick-adds a line to an invoice or a work order.</summary>
public sealed class ServiceItem
{
    public long Id { get; set; }
    public string Description { get; set; } = "";
    public double Price { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>2.15. Default service dates on an invoice line: "" none, "current" or "previous" month
    /// (<see cref="Rules.ServiceMonth"/>). Kept in service_item_dates, not on this 1.x table.</summary>
    public string ServiceDates { get; set; } = "";
}
