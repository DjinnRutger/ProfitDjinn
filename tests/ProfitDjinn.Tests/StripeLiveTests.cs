using Dapper;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;
using ProfitDjinn.Core.StripePay;
using SN = global::Stripe;

namespace ProfitDjinn.Tests;

/// <summary>Runs only when PROFITDJINN_STRIPE_TEST_KEY holds a Stripe test-mode key; skipped otherwise.</summary>
public sealed class StripeLiveFactAttribute : FactAttribute
{
    public const string Variable = "PROFITDJINN_STRIPE_TEST_KEY";

    public StripeLiveFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to a Stripe TEST key (sk_test_... or rk_test_...) to run against Stripe's test mode.";
    }
}

/// <summary>
/// 2.10. The real gateway against Stripe's test mode: the only tests that reach Stripe. Each run
/// creates one test customer and one test invoice in that account (test mode, no real money) and
/// pays it with Stripe's test card. Never a live key: the test refuses one.
/// </summary>
public class StripeLiveTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [StripeLiveFact]
    public void Send_pay_with_the_test_card_and_sync_records_the_payment_and_fee()
    {
        string key = Environment.GetEnvironmentVariable(StripeLiveFactAttribute.Variable)!.Trim();
        Assert.True(StripeKeyStore.Mode(key) == "test", "PROFITDJINN_STRIPE_TEST_KEY must be a test-mode key.");

        var s = new Store(Fixture.TempPaths());   // the real StripeGateway
        s.Settings.Set(SettingKeys.ExpensesEnabled, "true");
        s.Settings.Set(SettingKeys.StripeEnabled, "true");
        s.Stripe.SaveKey(key);
        Assert.True(s.Stripe.Enabled);

        string run = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        long customer = s.Customers.Create(new CustomerDraft($"ProfitDjinn live test {run}", "", "", "", "", "", "", "live-test@example.com", "", true)).Id;
        s.Stripe.CreateCustomer(customer, despiteSimilar: true);
        long invoice = s.Invoices.Create(new InvoiceDraft(customer, s.Invoices.NextNumber(), DateOnly.FromDateTime(DateTime.Today), "", "", "", false,
            new[] { new InvoiceLineDraft("Live test, 1.5 hours at $40", 1.5, 60, new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30)), new InvoiceLineDraft("Parts", 1, 12.34, new DateOnly(2026, 9, 15)) })).Id;
        // (A part-cent line is checked in the 2.15 test: one edited in the Dashboard can be a cent out, which is reported, not copied.)

        s.Stripe.SendInvoice(invoice);
        var link = s.Stripe.InvoiceLink(invoice)!;
        Assert.True(link.IsOpen);
        long due = StripeLines.Cents(s.Invoices.Get(invoice).BalanceDue);
        Assert.Equal(due, link.Data.AmountCents);
        Assert.StartsWith("https://invoice.stripe.com/", link.Data.Url);

        // The customer pays: Stripe's test card, attached to the customer first (Stripe requires it).
        var stripe = new SN.StripeClient(key);
        // 2.11.1: Stripe holds the real quantity and rate, and still asks for exactly the balance.
        var sent = stripe.V1.Invoices.Get(link.StripeId);
        Assert.Equal(due, sent.Total);
        // Stripe lists lines newest first; the gateway hands them back in the order they were sent.
        Assert.Equal(new[] { "Live test, 1.5 hours at $40", "Parts" },
            new StripeGateway(key).InvoiceLines(link.StripeId).Select(l => l.Description));
        var labor = sent.Lines.Data.Single(l => l.Description == "Live test, 1.5 hours at $40");
        Assert.Equal(1.5m, labor.QuantityDecimal);
        Assert.Equal(6000, labor.Amount);
        Assert.Equal((new DateTime(2026, 9, 1), new DateTime(2026, 9, 30)), (labor.Period.Start.Date, labor.Period.End.Date));
        var parts = sent.Lines.Data.Single(l => l.Description == "Parts");
        Assert.Equal((new DateTime(2026, 9, 15), new DateTime(2026, 9, 15)), (parts.Period.Start.Date, parts.Period.End.Date));
        output.WriteLine($"Look at how Stripe prints the dates: {link.Data.Url}");

        // 2.12: edited in Stripe, as the Dashboard's "Edit invoice" does: a revision with one item
        // added, finalized, which voids the original. Sync follows it and copies the lines back.
        var draft = stripe.V1.Invoices.Create(new SN.InvoiceCreateOptions
        {
            FromInvoice = new SN.InvoiceFromInvoiceOptions { Action = "revision", Invoice = link.StripeId },
        });
        stripe.V1.InvoiceItems.Create(new SN.InvoiceItemCreateOptions
        {
            Customer = s.Stripe.LinkedCustomer(customer)!.StripeId, Invoice = draft.Id, Amount = 2500, Currency = "usd", Description = "Added in Stripe",
        });
        var revision = stripe.V1.Invoices.FinalizeInvoice(draft.Id);
        Assert.Equal("void", stripe.V1.Invoices.Get(link.StripeId).Status);
        var pulled = s.Stripe.Sync();
        foreach (var problem in pulled.Problems) output.WriteLine("Problem: " + problem);
        Assert.Empty(pulled.Problems);
        output.WriteLine(Assert.Single(pulled.Revised));
        var after = s.Invoices.Get(invoice);
        Assert.Equal(new[] { "Live test, 1.5 hours at $40", "Parts", "Added in Stripe" }, after.Lines.Select(l => l.Description));
        Assert.Equal(1.5, after.Lines[0].Quantity);
        Assert.Equal(new DateOnly(2026, 9, 15), after.Lines[1].ServiceStart);
        Assert.Equal(due + 2500, StripeLines.Cents(after.BalanceDue));
        link = s.Stripe.InvoiceLink(invoice)!;
        Assert.Equal(revision.Id, link.StripeId);
        due += 2500;

        var card = stripe.V1.PaymentMethods.Attach("pm_card_visa",
            new SN.PaymentMethodAttachOptions { Customer = s.Stripe.LinkedCustomer(customer)!.StripeId });
        stripe.V1.Invoices.Pay(link.StripeId, new SN.InvoicePayOptions { PaymentMethod = card.Id });

        // The fee can take a moment to settle; later syncs pick it up.
        StripeSyncResult first = s.Stripe.Sync();
        Assert.Empty(first.Problems);
        Assert.Single(first.Payments);
        int fees = first.FeesRecorded;
        for (int i = 0; i < 6 && fees == 0; i++)
        {
            Thread.Sleep(5000);
            fees += s.Stripe.Sync().FeesRecorded;
        }

        var inv = s.Invoices.Get(invoice);
        Assert.True(inv.Paid);
        Assert.Equal(due / 100.0, inv.Payments.Single().Amount);
        Assert.Equal("stripe", inv.Payments.Single().Method);
        Assert.Equal(1, fees);
        double fee = s.Database.Run(db => db.ExecuteScalar<double>("SELECT amount FROM expenses"));
        Assert.InRange(fee, 0.01, 5.00);

        // Nothing new the second time.
        var again = s.Stripe.Sync();
        Assert.Empty(again.Payments);
        Assert.Equal(0, again.FeesRecorded);
    }

    /// <summary>
    /// 2.15. Create in Stripe (finalized, not emailed), limited to ACH, then Send as a separate call;
    /// and a Card-only invoice. Checks Stripe's own record: status, payment_method_types, auto_advance
    /// and whether an invoice.sent event exists. Both invoices are voided at the end (test mode).
    /// </summary>
    [StripeLiveFact]
    public void Create_without_email_limited_to_ach_then_send_and_a_card_only_invoice()
    {
        string key = Environment.GetEnvironmentVariable(StripeLiveFactAttribute.Variable)!.Trim();
        Assert.True(StripeKeyStore.Mode(key) == "test", "PROFITDJINN_STRIPE_TEST_KEY must be a test-mode key.");
        var s = new Store(Fixture.TempPaths());
        s.Settings.Set(SettingKeys.StripeEnabled, "true");
        s.Stripe.SaveKey(key);
        var stripe = new SN.StripeClient(key);
        DateTime started = DateTime.UtcNow.AddMinutes(-1);

        string run = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        long customer = s.Customers.Create(new CustomerDraft($"ProfitDjinn live test 2.15 {run}", "", "", "", "", "", "", "live-test@example.com", "", true,
            PreferredMethod: "ach")).Id;
        s.Stripe.CreateCustomer(customer, despiteSimilar: true);
        long ach = s.Invoices.Create(new InvoiceDraft(customer, s.Invoices.NextNumber(), DateOnly.FromDateTime(DateTime.Today), "", "", "", false,
            new[] { new InvoiceLineDraft("ACH only", 1, 25) })).Id;
        long card = s.Invoices.Create(new InvoiceDraft(customer, s.Invoices.NextNumber(), DateOnly.FromDateTime(DateTime.Today), "", "", "", false,
            new[] { new InvoiceLineDraft("Card only", 1, 30), new InvoiceLineDraft("Part-cent line", 1.5, 1.5 * 0.33) }, PaymentMethod: "credit_card")).Id;   // 49.5 cents

        output.WriteLine(s.Stripe.SendInvoice(ach, email: false).Message);
        var link = s.Stripe.InvoiceLink(ach)!;
        var created = stripe.V1.Invoices.Get(link.StripeId);
        Assert.Equal("open", created.Status);
        Assert.False(created.AutoAdvance);
        Assert.Equal(new[] { "us_bank_account" }, created.PaymentSettings.PaymentMethodTypes);
        Assert.False(link.Data.Emailed);
        output.WriteLine($"Dashboard link: {StripeUrls.Invoice(link.StripeId, link.Data.Livemode)}");

        bool Sent(string id) => stripe.V1.Events.List(new SN.EventListOptions
        {
            Type = "invoice.sent",
            Created = new SN.DateRangeOptions { GreaterThanOrEqual = started },
            Limit = 100,
        }).Data.Any(ev => ev.Data.Object is SN.Invoice i && i.Id == id);

        Thread.Sleep(3000);
        Assert.False(Sent(link.StripeId), "Create in Stripe must not send the invoice.");

        output.WriteLine(s.Stripe.SendInvoice(ach).Message);
        Assert.True(s.Stripe.InvoiceLink(ach)!.Data.Emailed);
        bool seen = false;
        for (int i = 0; i < 6 && !seen; i++) { Thread.Sleep(3000); seen = Sent(link.StripeId); }
        Assert.True(seen, "Send should raise invoice.sent.");

        output.WriteLine(s.Stripe.SendInvoice(card).Message);
        var cardInvoice = stripe.V1.Invoices.Get(s.Stripe.InvoiceLink(card)!.StripeId);
        Assert.Equal(new[] { "card" }, cardInvoice.PaymentSettings.PaymentMethodTypes);
        // A part-cent invoice: Stripe asks exactly the balance (a Rounding item, last, when needed), and the
        // gateway reads the lines back in the order they were sent (Stripe lists them newest first).
        Assert.Equal(StripeLines.Cents(s.Invoices.Get(card).BalanceDue), cardInvoice.Total);
        Assert.Equal(new[] { "Card only", "Part-cent line" },
            new StripeGateway(key).InvoiceLines(cardInvoice.Id).Select(l => l.Description).Where(d => d != StripeLines.RoundingText));

        s.Stripe.VoidInvoice(ach);
        s.Stripe.VoidInvoice(card);
    }
}
