using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Core.Rules;

/// <summary>
/// 2.10. Turns a ProfitDjinn invoice into Stripe invoice items, in cents, so that Stripe asks for
/// exactly the invoice's balance due:
/// - each line goes with its own quantity and unit price (2.11.1; decimals such as 1.5 hours are
///   fine). A line whose quantity times price cannot give its total (a quantity of 0 or less) goes
///   as one item of the total, with the quantity in the description;
/// - service dates go as the item's period (Stripe's own date field), not in the description;
/// - applied account credit and payments already received go as negative items;
/// - if rounding each line to cents leaves the sum a cent off the balance, a "Rounding" item
///   makes up the difference.
/// Money stays FLOAT dollars in ProfitDjinn; cents exist only here, at the boundary.
/// </summary>
public static class StripeLines
{
    /// <summary>Stripe's smallest charge in US dollars.</summary>
    public const long MinimumCents = 50;

    public static long Cents(double dollars) => (long)PyMath.Round(dollars * 100);

    public static IReadOnlyList<StripeLine> Map(Invoice invoice)
    {
        long due = Cents(invoice.BalanceDue);
        if (due <= 0)
            throw new UserFacingException($"Invoice {invoice.InvoiceNumber} has nothing left to pay, so there is nothing to send with Stripe.");
        if (due < MinimumCents)
            throw new UserFacingException($"Invoice {invoice.InvoiceNumber} owes ${PyMath.Money(invoice.BalanceDue)}. Stripe cannot collect less than $0.50, so record this payment by hand instead.");

        var lines = new List<StripeLine>();
        foreach (var l in invoice.Lines)
        {
            long cents = Cents(l.Amount);
            if (cents == 0) continue;
            var line = UnitCents(l, cents) is { } unit
                ? new StripeLine(Describe(l, withQuantity: false), cents, (decimal)l.Quantity, unit)
                : new StripeLine(Describe(l, withQuantity: true), cents);
            if (HasPeriod(l)) line = line with { ServiceStart = l.ServiceStart, ServiceEnd = l.ServiceEnd ?? l.ServiceStart };
            lines.Add(line);
        }
        if (Cents(invoice.CreditApplied) is var credit and > 0)
            lines.Add(new StripeLine("Account credit applied", -credit));
        if (Cents(invoice.AmountPaid) is var paid and > 0)
            lines.Add(new StripeLine("Payments received", -paid));

        long sum = lines.Sum(l => l.AmountCents);
        if (sum != due) lines.Add(new StripeLine("Rounding", due - sum));
        return lines;
    }

    /// <summary>
    /// The unit price in cents that, times the quantity, gives the line's total: whole cents when
    /// they do, otherwise up to four decimals of a cent (100 at $0.125, or $80 split over 3).
    /// Null when the line has to go as one item of its total.
    /// </summary>
    private static decimal? UnitCents(InvoiceLine l, long cents)
    {
        // Stripe takes quantities above zero with at most 12 decimals.
        if (!(l.Quantity > 0 && l.Quantity < 1e9) || Math.Abs(l.UnitPrice) > 1e9) return null;
        decimal quantity = (decimal)l.Quantity;
        if (quantity != Math.Round(quantity, 12)) return null;
        foreach (int decimals in new[] { 0, 4 })
        {
            decimal unit = Math.Round((decimal)l.UnitPrice * 100m, decimals);
            if (unit != 0 && Math.Abs(quantity * unit - cents) <= 0.5m) return unit;
        }
        return null;
    }

    /// <summary>A Stripe period needs a start, and an end no earlier. Dates that cannot be one
    /// ("through 09/30/26") stay in the description.</summary>
    private static bool HasPeriod(InvoiceLine l) => l.ServiceStart is { } start && (l.ServiceEnd ?? start) >= start;

    /// <summary>The line's description, with quantity and rate added when Stripe is not given them.</summary>
    private static string Describe(InvoiceLine l, bool withQuantity)
    {
        string text = string.IsNullOrWhiteSpace(l.Description) ? "Item" : l.Description.Trim();
        if (withQuantity && l.Quantity != 1 && l.Quantity != 0)
            text += $" ({PyMath.G(l.Quantity)} x ${PyMath.Money(l.UnitPrice)})";
        if (!HasPeriod(l) && l.ServiceText is { } service)
            text += $", {service}";
        // Stripe allows long descriptions, but keep the hosted page readable.
        return text.Length > 500 ? text[..500] : text;
    }
}
