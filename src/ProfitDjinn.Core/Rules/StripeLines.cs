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

        var lines = ItemLines(invoice).Select(p => p.Item).ToList();
        if (Cents(invoice.CreditApplied) is var credit and > 0)
            lines.Add(new StripeLine(CreditText, -credit));
        if (Cents(invoice.AmountPaid) is var paid and > 0)
            lines.Add(new StripeLine(PaidText, -paid));

        long sum = lines.Sum(l => l.AmountCents);
        if (sum != due) lines.Add(new StripeLine(RoundingText, due - sum));
        return lines;
    }

    // The items ProfitDjinn adds itself, which are not invoice lines.
    public const string CreditText = "Account credit applied";
    public const string PaidText = "Payments received";
    public const string RoundingText = "Rounding";

    /// <summary>2.12. True for a credit or payments item ProfitDjinn added, not an invoice line.
    /// (Rounding items are recognised in <see cref="FromStripe"/>.)</summary>
    public static bool IsOurs(StripeLine l) =>
        (l.Description == CreditText || l.Description == PaidText) && l.AmountCents < 0;

    /// <summary>
    /// 2.12. True when a Stripe item is the item a line was sent as. Stripe reads every item back
    /// with a quantity and unit price (a flat one as 1 x its total) and works the total out itself,
    /// so the total is not compared for a quantity item (any part-cent difference is the rounding item).
    /// </summary>
    public static bool Same(StripeLine stripe, StripeLine sent) =>
        stripe.Description == sent.Description
        && (stripe.Quantity ?? 1m) == (sent.Quantity ?? 1m)
        && (stripe.UnitCents ?? stripe.AmountCents) == (sent.UnitCents ?? sent.AmountCents)
        && stripe.ServiceStart == sent.ServiceStart
        && (stripe.ServiceEnd ?? stripe.ServiceStart) == (sent.ServiceEnd ?? sent.ServiceStart);

    /// <summary>Each invoice line that goes to Stripe (zero-amount lines do not), with the item it becomes.</summary>
    public static List<(int Index, StripeLine Item)> ItemLines(Invoice invoice)
    {
        var items = new List<(int, StripeLine)>();
        for (int i = 0; i < invoice.Lines.Count; i++)
        {
            var l = invoice.Lines[i];
            long cents = Cents(l.Amount);
            if (cents == 0) continue;
            var line = UnitCents(l, cents) is { } unit
                ? new StripeLine(Describe(l, withQuantity: false), cents, (decimal)l.Quantity, unit)
                : new StripeLine(Describe(l, withQuantity: true), cents);
            if (HasPeriod(l)) line = line with { ServiceStart = l.ServiceStart, ServiceEnd = l.ServiceEnd ?? l.ServiceStart };
            items.Add((i, line));
        }
        return items;
    }

    /// <summary>
    /// 2.12. The invoice's lines rebuilt from a Stripe invoice edited in the Stripe Dashboard.
    /// The items ProfitDjinn added (<see cref="IsOurs"/>) are left out. An item that is exactly what
    /// a ProfitDjinn line sends keeps that line as it is (its description without the added
    /// quantity text, its own dates); any other item becomes a new line of its total, quantity and
    /// service period. Zero-amount lines (never sent) stay where they were. <paramref name="unchanged"/>
    /// is true when Stripe's items are just the invoice's own lines, in order.
    /// </summary>
    public static List<InvoiceLineDraft> FromStripe(Invoice invoice, IReadOnlyList<StripeLine> stripeItems, out bool unchanged)
    {
        // Map and the gateway can each add one rounding item of a few cents (part-cent invoices). They
        // were sent last, but an item added in the Stripe Dashboard comes after them (seen live in
        // 2.15), so they are dropped wherever they are.
        var raw = stripeItems.Where(i => !(i.Description == RoundingText && (i.Quantity ?? 1m) == 1m && Math.Abs(i.AmountCents) < 100)).ToList();
        var items = raw.Where(i => !IsOurs(i)).ToList();
        var ours = ItemLines(invoice);
        var used = new bool[ours.Count];
        unchanged = items.Count == ours.Count;
        var result = new List<InvoiceLineDraft>();
        for (int k = 0; k < items.Count; k++)
        {
            // Prefer the line in the same position, so identical lines keep their order.
            int match = -1;
            if (k < ours.Count && !used[k] && Same(items[k], ours[k].Item)) match = k;
            else
                for (int j = 0; j < ours.Count && match < 0; j++)
                    if (!used[j] && Same(items[k], ours[j].Item)) match = j;
            if (match >= 0)
            {
                used[match] = true;
                if (match != k) unchanged = false;
                result.Add(Draft(invoice.Lines[ours[match].Index]));
            }
            else
            {
                unchanged = false;
                result.Add(Draft(items[k]));
            }
        }
        if (unchanged) return invoice.Lines.Select(Draft).ToList();
        for (int i = 0; i < invoice.Lines.Count; i++)
            if (Cents(invoice.Lines[i].Amount) == 0)
                result.Insert(Math.Min(i, result.Count), Draft(invoice.Lines[i]));
        return result;
    }

    private static InvoiceLineDraft Draft(InvoiceLine l) => new(l.Description, l.Quantity, l.Amount, l.ServiceStart, l.ServiceEnd);

    private static InvoiceLineDraft Draft(StripeLine s) => new(
        s.Description,
        s.Quantity is { } q && q > 0 ? (double)q : 1.0,
        s.AmountCents / 100.0,
        s.ServiceStart,
        s.ServiceEnd == s.ServiceStart ? null : s.ServiceEnd);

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
