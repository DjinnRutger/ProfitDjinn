using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Pdf;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;

namespace ProfitDjinn.Tests;

/// <summary>2.11. The invoice PDF shows payments made, the balance due, and "Paid" once paid in full.</summary>
public class InvoicePdfPaymentTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);

    private static (Store s, long id) Invoice(double amount = 500)
    {
        var s = Fixture.FreshStore(Today);
        long c = s.Customers.Create(new CustomerDraft("Acme", "", "", "", "", "", "", "", "", true)).Id;
        long id = s.Invoices.Create(new InvoiceDraft(c, "INV1001", Today, "", "", "", false,
            new[] { new InvoiceLineDraft("Work", 1, amount) })).Id;
        return (s, id);
    }

    private static List<string> Labels(Invoice inv) => InvoicePdf.TotalRows(inv).Select(r => r.Label).ToList();

    private static int Pages(byte[] pdf) => PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import).PageCount;

    [Fact]
    public void An_unpaid_invoice_keeps_its_old_totals()
    {
        var (s, id) = Invoice();
        var inv = s.Invoices.Get(id);
        var row = Assert.Single(InvoicePdf.TotalRows(inv));
        Assert.Equal(new InvoicePdf.TotalRow("Total:", "$500.00", Bold: true), row);
        Assert.Null(InvoicePdf.PaidInFullText(inv));
    }

    [Fact]
    public void A_partial_payment_is_listed_with_the_new_balance_due()
    {
        var (s, id) = Invoice();
        s.Invoices.RecordPayment(id, 200, "check", "1042", new DateOnly(2026, 12, 5), "private note");
        var inv = s.Invoices.Get(id);

        var rows = InvoicePdf.TotalRows(inv);
        Assert.Equal(new[] { "Invoice Total:", "Payment 2026-12-05, Check #1042:", "Balance Due:" }, rows.Select(r => r.Label));
        Assert.Equal("-$200.00", rows[1].Amount);
        Assert.Equal(new InvoicePdf.TotalRow("Balance Due:", "$300.00", Bold: true), rows[2]);
        Assert.DoesNotContain(rows, r => r.Label.Contains("private"));
        Assert.Null(InvoicePdf.PaidInFullText(inv));
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(InvoicePdf.Render(inv, s.Settings.Company()), 0, 4));
    }

    [Fact]
    public void A_paid_invoice_lists_every_payment_and_says_how_it_was_paid()
    {
        var (s, id) = Invoice();
        s.Invoices.RecordPayment(id, 200, "check", "1042", new DateOnly(2026, 12, 5), null);
        s.Invoices.RecordPayment(id, 300, "venmo", null, new DateOnly(2026, 12, 10), null);
        var inv = s.Invoices.Get(id);
        Assert.True(inv.Paid);

        var rows = InvoicePdf.TotalRows(inv);
        Assert.Equal(new[] { "Invoice Total:", "Payment 2026-12-05, Check #1042:", "Payment 2026-12-10, Venmo:", "Balance Due:" },
            rows.Select(r => r.Label));
        Assert.Equal("$0.00", rows[^1].Amount);
        Assert.Equal($"Paid in full on {inv.PaidDate:yyyy-MM-dd} by Check, Venmo. Thank you.", InvoicePdf.PaidInFullText(inv));
        Assert.Equal(1, Pages(InvoicePdf.Render(inv, s.Settings.Company())));
    }

    [Fact]
    public void Credit_and_overpayment_show_in_the_totals()
    {
        var (s, id) = Invoice(100);
        var inv = s.Invoices.Get(id);
        inv.CreditApplied = 20;
        inv.Payments.Add(new Payment { Amount = 90, Method = "cash", Date = Today });
        inv.Paid = true;
        inv.PaidDate = Today;

        Assert.Equal(new[] { "Subtotal:", "Credit:", "Invoice Total:", "Payment 2026-12-12, Cash:", "Overpaid, credited to account:", "Balance Due:" },
            Labels(inv));
        Assert.Equal("$10.00", InvoicePdf.TotalRows(inv)[4].Amount);
    }

    [Fact]
    public void Marked_paid_with_no_payment_records_still_reads_as_paid()
    {
        var (s, id) = Invoice(75);
        var inv = s.Invoices.Get(id);
        inv.Paid = true;
        inv.PaidDate = new DateOnly(2025, 3, 1);

        Assert.Equal(new[] { "Invoice Total:", "Paid 2025-03-01:", "Balance Due:" }, Labels(inv));
        Assert.Equal("Paid in full on 2025-03-01. Thank you.", InvoicePdf.PaidInFullText(inv));
    }

    [Fact]
    public void A_paid_invoice_drops_the_pay_online_link()
    {
        var (s, id) = Invoice();
        s.Invoices.RecordPayment(id, 500, "cash", null, Today, null);
        var inv = s.Invoices.Get(id);
        Assert.False(InvoicePdf.ShowsPayOnline(inv, "https://invoice.stripe.com/i/test"));

        var (s2, id2) = Invoice();
        s2.Invoices.RecordPayment(id2, 100, "cash", null, Today, null);
        Assert.True(InvoicePdf.ShowsPayOnline(s2.Invoices.Get(id2), "https://invoice.stripe.com/i/test"));
    }

    [Fact]
    public void Many_payments_push_the_totals_onto_a_new_page_rather_than_off_it()
    {
        var (s, id) = Invoice(10_000);
        var inv = s.Invoices.Get(id);
        for (int i = 0; i < 60; i++)
            inv.Payments.Add(new Payment { Amount = 10, Method = "cash", Date = Today });
        Assert.True(Pages(InvoicePdf.Render(inv, s.Settings.Company())) >= 2);
    }
}
