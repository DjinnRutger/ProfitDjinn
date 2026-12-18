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
            new[] { new InvoiceLineDraft("Live test, 1.5 hours at $40", 1.5, 60, new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30)), new InvoiceLineDraft("Parts", 1, 12.34, new DateOnly(2026, 9, 15)),
                new InvoiceLineDraft("Part-cent line", 1.5, 1.5 * 0.33) })).Id;   // 49.5 cents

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
        Assert.Empty(pulled.Problems);
        output.WriteLine(Assert.Single(pulled.Revised));
        var after = s.Invoices.Get(invoice);
        Assert.Equal(new[] { "Live test, 1.5 hours at $40", "Parts", "Part-cent line", "Added in Stripe" }, after.Lines.Select(l => l.Description));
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
}
