using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Core.Rules;

/// <summary>
/// 2.10. Turns a ProfitDjinn invoice into Stripe invoice items, in cents, so that Stripe asks for
/// exactly the invoice's balance due:
/// - each line goes as one item of its total (Stripe quantities are whole numbers; 1.5 hours is
///   shown in the description instead);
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
            lines.Add(new StripeLine(Describe(l), cents));
        }
        if (Cents(invoice.CreditApplied) is var credit and > 0)
            lines.Add(new StripeLine("Account credit applied", -credit));
        if (Cents(invoice.AmountPaid) is var paid and > 0)
            lines.Add(new StripeLine("Payments received", -paid));

        long sum = lines.Sum(l => l.AmountCents);
        if (sum != due) lines.Add(new StripeLine("Rounding", due - sum));
        return lines;
    }

    /// <summary>The line's description, with quantity and rate when it is not one of something.</summary>
    public static string Describe(InvoiceLine l)
    {
        string text = string.IsNullOrWhiteSpace(l.Description) ? "Item" : l.Description.Trim();
        if (l.Quantity != 1 && l.Quantity != 0)
            text += $" ({PyMath.G(l.Quantity)} x ${PyMath.Money(l.UnitPrice)})";
        if (l.ServiceText is { } service)
            text += $", {service}";
        // Stripe allows long descriptions, but keep the hosted page readable.
        return text.Length > 500 ? text[..500] : text;
    }
}
