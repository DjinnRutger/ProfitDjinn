using Dapper;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Tests;

/// <summary>
/// 2.12: invoices edited in the Stripe Dashboard come back on sync (Stripe voids the original and
/// issues a revision), customer and invoice syncs, against the fake Stripe. No network.
/// </summary>
public class StripeSyncTests
{
    private static readonly DateOnly Today = new(2026, 12, 4);
    private const string TestKey = "rk_test_51FakeKeyForProfitDjinnTests0000000000";

    private sealed record Env(Store S, FakeStripeGateway Fake);

    private static Env Open()
    {
        var fake = new FakeStripeGateway();
        var s = new Store(Fixture.TempPaths(), () => Today, stripe: _ => fake);
        s.Settings.Set(SettingKeys.ExpensesEnabled, "true");
        s.Settings.Set(SettingKeys.StripeEnabled, "true");
        s.Stripe.SaveKey(TestKey);
        return new Env(s, fake);
    }

    private static long Linked(Env e, string name = "Maple Street HOA", string email = "board@maplestreet.example", string phone = "402-555-0142")
    {
        long id = e.S.Customers.Create(new CustomerDraft(name, "", "12 Maple St", "Omaha", "NE", "68102", phone, email, "", true)).Id;
        e.S.Stripe.CreateCustomer(id, despiteSimilar: false);
        return id;
    }

    private static long Sent(Env e, long customer, params InvoiceLineDraft[] lines)
    {
        long id = e.S.Invoices.Create(new InvoiceDraft(customer, e.S.Invoices.NextNumber(), Today, "", "", "", false, lines)).Id;
        e.S.Stripe.SendInvoice(id);
        return id;
    }

    private static string StripeIdOf(Env e, long invoiceId) => e.S.Stripe.InvoiceLink(invoiceId)!.StripeId;

    private static List<StripeLine> SentLines(Env e, string stripeId) => e.Fake.Current.Invoices.Single(i => i.Id == stripeId).Lines;

    private static int Calls(Env e, string name) => e.Fake.Current.Calls.Count(c => c == name);

    [Fact]
    public void Edited_lines_are_copied_and_the_link_moves_to_the_revision()
    {
        var e = Open();
        long id = Sent(e, Linked(e),
            new InvoiceLineDraft("Lawn care", 1, 150),
            new InvoiceLineDraft("Mulch", 3, 60, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30)));
        string original = StripeIdOf(e, id);
        var sent = SentLines(e, original);

        // In the Dashboard: lawn care untouched, mulch now 4 bags, a hedge trim added.
        var rev = e.Fake.Revise(original, new[]
        {
            sent[0],
            new StripeLine("Mulch", 8000, 4m, 2000m, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30)),
            new StripeLine("Hedge trim", 4500),
        });
        int createsBefore = Calls(e, "create-invoice");

        var result = e.S.Stripe.Sync();

        var inv = e.S.Invoices.Get(id);
        Assert.Equal(new[] { "Lawn care", "Mulch", "Hedge trim" }, inv.Lines.Select(l => l.Description));
        Assert.Equal(new[] { 150.0, 80.0, 45.0 }, inv.Lines.Select(l => l.Amount));
        Assert.Equal(new[] { 1.0, 4.0, 1.0 }, inv.Lines.Select(l => l.Quantity));
        Assert.Equal(new DateOnly(2026, 11, 30), inv.Lines[1].ServiceEnd);
        Assert.Null(inv.Lines[2].ServiceStart);
        Assert.Equal(275.0, inv.BalanceDue);
        Assert.Equal(rev.Id, StripeIdOf(e, id));
        Assert.True(e.S.Stripe.InvoiceLink(id)!.IsOpen);
        Assert.Contains("its lines were copied here", Assert.Single(result.Revised));
        Assert.Empty(result.Problems);
        // The voided copy stays as history, linked to nothing.
        Assert.Equal(1, e.S.Database.Run(db => db.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM external_links WHERE entity = 'invoice' AND external_id = @original AND local_id IS NULL", new { original })));
        // A sync never creates or voids anything in Stripe.
        Assert.Equal(createsBefore, Calls(e, "create-invoice"));
        Assert.Equal(0, Calls(e, "void"));

        // The customer pays the revised invoice: the payment comes in as usual.
        e.Fake.Pay(rev.Id);
        var paid = e.S.Stripe.Sync();
        Assert.Equal(275.0, Assert.Single(paid.Payments).Amount);
        Assert.True(e.S.Invoices.Get(id).Paid);
    }

    [Fact]
    public void A_revision_with_the_same_items_leaves_every_line_exactly_as_it_was()
    {
        var e = Open();
        long id = Sent(e, Linked(e),
            new InvoiceLineDraft("Lawn care", 1.5, 60, new DateOnly(2026, 11, 14)),
            new InvoiceLineDraft("Note: gate code 1234", 1, 0),
            new InvoiceLineDraft("Discount", -1, -20),
            new InvoiceLineDraft("Hours", 3, 100),
            new InvoiceLineDraft("Part-cent", 1.5, 1.5 * 0.33));   // 49.5 cents: Stripe rounds it, a rounding item follows
        var before = e.S.Invoices.Get(id).Lines.Select(l => (l.Description, l.Quantity, l.Amount, l.ServiceStart, l.ServiceEnd)).ToList();
        string original = StripeIdOf(e, id);
        // Only the memo or due date changed in the Dashboard: the items are the same.
        var rev = e.Fake.Revise(original, SentLines(e, original));

        var result = e.S.Stripe.Sync();

        Assert.Equal(before, e.S.Invoices.Get(id).Lines.Select(l => (l.Description, l.Quantity, l.Amount, l.ServiceStart, l.ServiceEnd)).ToList());
        Assert.Contains("its lines are the same", Assert.Single(result.Revised));
        Assert.Equal(rev.Id, StripeIdOf(e, id));
    }

    [Fact]
    public void Lines_are_not_copied_when_stripe_added_tax_and_the_payment_still_comes_in()
    {
        var e = Open();
        long id = Sent(e, Linked(e), new InvoiceLineDraft("Lawn care", 1, 150));
        string original = StripeIdOf(e, id);
        var rev = e.Fake.Revise(original, new[] { new StripeLine("Lawn care", 15000, 1m, 15000m), new StripeLine("Edging", 2000) }, adjustmentCents: 1190);

        var result = e.S.Stripe.Sync();

        Assert.Equal(new[] { "Lawn care" }, e.S.Invoices.Get(id).Lines.Select(l => l.Description));
        Assert.Contains("were not copied", Assert.Single(result.Problems));
        Assert.Equal(rev.Id, StripeIdOf(e, id));

        e.Fake.Pay(rev.Id);
        Assert.Equal(181.90, Assert.Single(e.S.Stripe.Sync().Payments).Amount);
    }

    [Fact]
    public void A_discount_added_in_stripe_is_paid_and_the_rest_stays_due_here()
    {
        var e = Open();
        long id = Sent(e, Linked(e), new InvoiceLineDraft("Lawn care", 1, 150));
        string original = StripeIdOf(e, id);
        var rev = e.Fake.Revise(original, SentLines(e, original), adjustmentCents: -1000);

        Assert.Contains("Stripe now asks for $140.00 and ProfitDjinn for $150.00", Assert.Single(e.S.Stripe.Sync().Problems));
        e.Fake.Pay(rev.Id);
        var paid = e.S.Stripe.Sync();

        // Smaller than the balance: recorded all the same (the partial-payment rule is for hand payments).
        Assert.Equal(140.0, Assert.Single(paid.Payments).Amount);
        var inv = e.S.Invoices.Get(id);
        Assert.False(inv.Paid);
        Assert.Equal(10.0, inv.BalanceDue);
        Assert.Equal("paid", e.S.Stripe.InvoiceLink(id)!.Data.Status);
    }

    [Fact]
    public void An_invoice_revised_before_this_version_is_found_once()
    {
        var e = Open();
        long id = Sent(e, Linked(e), new InvoiceLineDraft("Lawn care", 1, 150));
        string original = StripeIdOf(e, id);
        var rev = e.Fake.Revise(original, new[] { new StripeLine("Lawn care", 17500, 1m, 17500m) });
        // What a 2.11 sync left behind: the original marked void and settled, the revision unseen.
        e.S.Database.InTransaction((db, tx) =>
        {
            var row = StripeLinks.ByLocal(db, tx, StripeLinks.Invoice, id)!;
            var old = StripeLinks.FromJson<InvoiceLinkData>(row);
            db.Execute("UPDATE external_links SET data = @data WHERE id = @Id",
                new { data = StripeLinks.ToJson(new InvoiceLinkData(old.Number, old.Url, "void", old.Livemode, old.Emailed, old.AmountCents, id, Settled: true)), row.Id }, tx);
        });

        e.S.Stripe.Sync();
        Assert.Equal(rev.Id, StripeIdOf(e, id));
        Assert.Equal(175.0, e.S.Invoices.Get(id).Total);

        // A voided invoice with no revision is asked about once, then left alone.
        long other = Sent(e, e.S.Invoices.Get(id).CustomerId, new InvoiceLineDraft("Snow removal", 1, 90));
        e.S.Stripe.VoidInvoice(other);
        string otherStripe = StripeIdOf(e, other);
        int reads = Calls(e, "invoice");
        e.S.Stripe.Sync(new[] { other });
        e.S.Stripe.Sync(new[] { other });
        Assert.Equal(reads, Calls(e, "invoice"));
        Assert.Equal(otherStripe, StripeIdOf(e, other));
    }

    [Fact]
    public void An_invoice_sync_asks_stripe_about_that_invoice_only()
    {
        var e = Open();
        long customer = Linked(e);
        long a = Sent(e, customer, new InvoiceLineDraft("Lawn care", 1, 150));
        long b = Sent(e, customer, new InvoiceLineDraft("Snow removal", 1, 90));
        e.Fake.Pay(StripeIdOf(e, b));
        int reads = Calls(e, "invoice");

        var result = e.S.Stripe.Sync(new[] { a });

        Assert.Equal(reads + 1, Calls(e, "invoice"));
        Assert.Empty(result.Payments);
        Assert.False(e.S.Invoices.Get(b).Paid);
        Assert.Single(e.S.Stripe.Sync(new[] { b }).Payments);
    }

    [Fact]
    public void A_customer_sync_reads_their_stripe_details_and_their_invoices()
    {
        var e = Open();
        long customer = Linked(e);
        long other = Linked(e, "Oak Lane Dental", "front@oaklane.example", "402-555-0199");
        long mine = Sent(e, customer, new InvoiceLineDraft("Lawn care", 1, 150));
        long theirs = Sent(e, other, new InvoiceLineDraft("Window wash", 1, 75));
        e.Fake.SetEmail(e.S.Stripe.LinkedCustomer(customer)!.StripeId, "treasurer@maplestreet.example");
        e.Fake.Pay(StripeIdOf(e, mine));
        e.Fake.Pay(StripeIdOf(e, theirs));

        var result = e.S.Stripe.SyncCustomer(customer);

        Assert.Equal("treasurer@maplestreet.example", e.S.Stripe.LinkedCustomer(customer)!.Data.Email);
        Assert.Equal(150.0, Assert.Single(result.Payments).Amount);
        Assert.True(e.S.Invoices.Get(mine).Paid);
        Assert.False(e.S.Invoices.Get(theirs).Paid);
    }

    [Fact]
    public void A_customer_sync_refuses_an_unlinked_customer()
    {
        var e = Open();
        long id = e.S.Customers.Create(new CustomerDraft("Unlinked Co", "", "", "", "", "", "", "", "", true)).Id;
        Assert.Contains("not linked", Assert.Throws<UserFacingException>(() => e.S.Stripe.SyncCustomer(id)).Message);
    }

    [Fact]
    public void Rebuild_strips_only_what_profitdjinn_added()
    {
        var inv = new ProfitDjinn.Core.Model.Invoice { InvoiceNumber = "INV1", Lines = { new() { Description = "Lawn care", Quantity = 1, Amount = 150 } } };
        var items = new List<StripeLine>
        {
            new("Lawn care", 15000, 1m, 15000m),
            new("Payments received", 2500, 1m, 2500m),   // positive: someone's real line with that name
            new("Rounding", 300, 1m, 300m),              // a dollar or more: someone's real line
            new("Payments received", -5000, 1m, -5000m),
            new("Account credit applied", -1000, 1m, -1000m),
            new("Rounding", 1, 1m, 1m),                  // last two: ours (Map's and the gateway's)
            new("Rounding", -1, 1m, -1m),
        };
        var lines = StripeLines.FromStripe(inv, items, out bool unchanged);
        Assert.False(unchanged);
        Assert.Equal(new[] { "Lawn care", "Payments received", "Rounding" }, lines.Select(l => l.Description));
        Assert.Equal(25.0, lines[1].Amount);
        Assert.Equal(3.0, lines[2].Amount);
    }

    [Fact]
    public void Our_rounding_item_is_dropped_when_a_dashboard_item_comes_after_it()
    {
        // 2.15, seen live: an item added in the Stripe Dashboard comes after the Rounding item sent last.
        var inv = new ProfitDjinn.Core.Model.Invoice { InvoiceNumber = "INV1", Lines = { new() { Description = "Lawn care", Quantity = 1, Amount = 150 } } };
        var items = new List<StripeLine>
        {
            new("Lawn care", 15000, 1m, 15000m),
            new("Rounding", -1, 1m, -1m),
            new("Added in Stripe", 2500, 1m, 2500m),
        };
        var lines = StripeLines.FromStripe(inv, items, out bool unchanged);
        Assert.False(unchanged);
        Assert.Equal(new[] { "Lawn care", "Added in Stripe" }, lines.Select(l => l.Description));
    }
    // ------------------------------------------------------------------ 2.12: changed here, then pushed

    private static Notice ChangeLines(Env e, long id, params InvoiceLineDraft[] lines)
    {
        var i = e.S.Invoices.Get(id);
        return e.S.Invoices.Update(id, new InvoiceDraft(i.CustomerId, i.InvoiceNumber, i.Date, i.Notes ?? "", i.Term1 ?? "", i.Term2 ?? "", false, lines));
    }

    [Fact]
    public void A_background_sync_reports_a_change_made_here_and_never_voids_or_sends()
    {
        var e = Open();
        long id = Sent(e, Linked(e), new InvoiceLineDraft("Lawn care", 1, 150));
        ChangeLines(e, id, new InvoiceLineDraft("Lawn care", 1, 150), new InvoiceLineDraft("Edging", 1, 25));
        int creates = Calls(e, "create-invoice");

        var result = e.S.Stripe.Sync();

        var changed = Assert.Single(result.ChangedHere);
        Assert.Equal((id, 150.0, 175.0), (changed.Id, changed.StripeAmount, changed.Due));
        Assert.Contains("1 invoice changed here, not yet updated in Stripe", result.Summary()!.Message);
        Assert.Equal(0, Calls(e, "void"));
        Assert.Equal(creates, Calls(e, "create-invoice"));
        Assert.Equal("open", e.Fake.Current.Invoices.Single().Status);
    }

    [Fact]
    public void Pushing_voids_the_old_stripe_copy_and_sends_the_new_lines()
    {
        var e = Open();
        long id = Sent(e, Linked(e), new InvoiceLineDraft("Lawn care", 1, 150));
        string old = StripeIdOf(e, id);
        ChangeLines(e, id, new InvoiceLineDraft("Lawn care", 1, 150), new InvoiceLineDraft("Edging", 1, 25));

        var notice = e.S.Stripe.PushChanges(id);

        Assert.Equal(NoticeKind.Success, notice.Kind);
        Assert.Contains("was voided", notice.Message);
        var stripe = e.Fake.Current.Invoices;
        Assert.Equal(new[] { "void", "open" }, stripe.Select(x => x.Status));
        Assert.Equal(17500, stripe[1].Total);
        var link = e.S.Stripe.InvoiceLink(id)!;
        Assert.NotEqual(old, link.StripeId);
        Assert.Equal(stripe[1].Id, link.StripeId);
        Assert.False(link.Data.ChangedHere);
        Assert.NotNull(e.S.Stripe.PaymentUrl(id));
        Assert.Empty(e.S.Stripe.Sync().ChangedHere);
        // Nothing left to push.
        Assert.Throws<UserFacingException>(() => e.S.Stripe.PushChanges(id));
    }

    [Fact]
    public void Paid_in_stripe_before_the_push_is_recorded_and_not_sent_again()
    {
        var e = Open();
        long id = Sent(e, Linked(e), new InvoiceLineDraft("Lawn care", 1, 150));
        ChangeLines(e, id, new InvoiceLineDraft("Lawn care", 1, 150), new InvoiceLineDraft("Edging", 1, 25));
        e.Fake.Pay(StripeIdOf(e, id));
        int creates = Calls(e, "create-invoice");

        var notice = e.S.Stripe.PushChanges(id);

        Assert.Equal(NoticeKind.Warning, notice.Kind);
        Assert.Contains("paid in Stripe before the change was sent: $150.00 recorded", notice.Message);
        Assert.Contains("$25.00 is still due here", notice.Message);
        Assert.Equal(0, Calls(e, "void"));
        Assert.Equal(creates, Calls(e, "create-invoice"));
        Assert.Equal(25.0, e.S.Invoices.Get(id).BalanceDue);
        // The rest can be sent on its own.
        e.S.Stripe.SendInvoice(id);
        Assert.Equal(2500, e.Fake.Current.Invoices[^1].Total);
    }

    [Fact]
    public void A_send_that_would_be_refused_is_refused_before_anything_is_voided()
    {
        var e = Open();
        long id = Sent(e, Linked(e), new InvoiceLineDraft("Lawn care", 1, 150));
        ChangeLines(e, id, new InvoiceLineDraft("Lawn care", 1, 0.40));

        Assert.Contains("less than $0.50", Assert.Throws<UserFacingException>(() => e.S.Stripe.PushChanges(id)).Message);
        Assert.Equal(0, Calls(e, "void"));
        Assert.Equal("open", e.Fake.Current.Invoices.Single().Status);
        Assert.True(e.S.Stripe.InvoiceLink(id)!.Data.ChangedHere);
    }

    [Fact]
    public void An_invoice_edited_on_both_sides_keeps_its_lines_and_is_not_offered_for_sending()
    {
        var e = Open();
        long id = Sent(e, Linked(e), new InvoiceLineDraft("Lawn care", 1, 150));
        string original = StripeIdOf(e, id);
        ChangeLines(e, id, new InvoiceLineDraft("Lawn care", 1, 160));
        var rev = e.Fake.Revise(original, new[] { new StripeLine("Lawn care", 17000, 1m, 17000m) });

        var result = e.S.Stripe.Sync();

        Assert.Contains("edited both here and in Stripe", Assert.Single(result.Problems));
        Assert.Empty(result.ChangedHere);
        Assert.Equal(160.0, e.S.Invoices.Get(id).Total);
        var link = e.S.Stripe.InvoiceLink(id)!;
        Assert.Equal(rev.Id, link.StripeId);
        Assert.True(link.Data.ChangedHere);
        // Once compared, the user can send this version from the card (a later sync offers it).
        Assert.Single(e.S.Stripe.Sync().ChangedHere);
    }
}
