using Dapper;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Tests;

/// <summary>2.13: recurring invoices that wait in the Pending Approval queue.</summary>
public class ApprovalQueueTests
{
    private sealed class Clock
    {
        public DateOnly Day;
        public Store Store = null!;
        public RecurringInvoiceService R => Store.RecurringInvoices;
    }

    private static Clock Open(DateOnly day)
    {
        var c = new Clock { Day = day };
        c.Store = new Store(Fixture.TempPaths(), () => c.Day);
        return c;
    }

    private static long Customer(Store s, string name = "Maple Street HOA") =>
        s.Customers.Create(new CustomerDraft(name, "", "", "", "", "", "", "", "", true)).Id;

    private static long Schedule(Clock c, long customer, DateOnly start, bool approval = true) =>
        c.R.Create(new RecurringInvoiceDraft(customer, BillingInterval.Month, start, start.Day, null, "Thanks for {month}",
            "Due in 30 days", "", true,
            new[] { new InvoiceLineDraft("Platform - {month} {year}", 1, 500), new InvoiceLineDraft("Support", 2, 80, BillPeriod: true) },
            RequireApproval: approval)).Id;

    private static int Count(Store s, string sql) => s.Database.Run(db => db.ExecuteScalar<int>(sql));

    [Fact]
    public void A_schedule_needing_approval_makes_pending_invoices_not_invoices()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long id = Schedule(c, Customer(c.Store), new DateOnly(2026, 10, 1));

        var run = c.R.GenerateDue();

        Assert.Empty(run.Created);
        Assert.Equal(new[] { new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1) }, run.Pending.Select(p => p.Date));
        Assert.Empty(c.Store.Invoices.List());
        var pending = c.R.ListPending();
        Assert.Equal(3, pending.Count);
        var nov = pending[1];
        Assert.Equal(new DateOnly(2026, 11, 1), nov.InvoiceDate);
        Assert.Equal("Thanks for November", nov.Notes);
        Assert.Equal(new[] { "Platform - November 2026", "Support" }, nov.Lines.Select(l => l.Description));
        Assert.Equal(new DateOnly(2026, 11, 30), nov.Lines[1].ServiceEnd);
        Assert.Equal(580.0, nov.Total);
        Assert.Contains("3 recurring invoices waiting for approval", RecurringInvoiceService.Summarize(run)!.Message);
        // The dates are used up: a second run makes nothing.
        Assert.Empty(c.R.GenerateDue().Pending);
        Assert.Equal(new DateOnly(2027, 1, 1), c.R.Get(id).NextDate);
    }

    [Fact]
    public void Pending_invoices_are_in_no_figure()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        Schedule(c, Customer(c.Store), new DateOnly(2026, 10, 1));
        var before = (c.Store.Invoices.UnpaidSummary(), c.Store.Reports.Dashboard() with { RecentInvoices = Array.Empty<Invoice>() },
            c.Store.Profit.Report(2026, ProfitBasis.Accrual).Income, c.Store.Invoices.NextNumber());

        c.R.GenerateDue();

        Assert.Equal(before, (c.Store.Invoices.UnpaidSummary(), c.Store.Reports.Dashboard() with { RecentInvoices = Array.Empty<Invoice>() },
            c.Store.Profit.Report(2026, ProfitBasis.Accrual).Income, c.Store.Invoices.NextNumber()));
        Assert.Equal(0, Count(c.Store, "SELECT COUNT(*) FROM invoices"));
    }

    [Fact]
    public void Approving_makes_the_invoice_with_the_next_number_and_the_scheduled_date()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long id = Schedule(c, Customer(c.Store), new DateOnly(2026, 11, 1));
        c.R.GenerateDue();
        var (nov, dec) = (c.R.ListPending()[0], c.R.ListPending()[1]);
        string next = c.Store.Invoices.NextNumber();

        // Approved out of order: numbers go by approval, dates stay the schedule's.
        var first = c.R.Approve(dec.Id);
        var second = c.R.Approve(nov.Id);

        Assert.Equal(next, first.InvoiceNumber);
        var invoice = c.Store.Invoices.Get(first.InvoiceId);
        Assert.Equal(new DateOnly(2026, 12, 1), invoice.Date);
        Assert.Equal(580.0, invoice.Total);
        Assert.False(invoice.Paid);
        var support = invoice.Lines.Single(l => l.Description == "Support");
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), (support.ServiceStart, support.ServiceEnd));
        Assert.Equal(new DateOnly(2026, 11, 1), c.Store.Invoices.Get(second.InvoiceId).Date);
        Assert.Empty(c.R.ListPending());
        Assert.Equal(2, Count(c.Store, $"SELECT COUNT(*) FROM recurring_invoice_runs WHERE recurring_id = {id} AND invoice_id IS NOT NULL"));
        Assert.Throws<UserFacingException>(() => c.R.Approve(nov.Id));
    }

    [Fact]
    public void Edits_in_the_queue_go_onto_the_invoice()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        Schedule(c, Customer(c.Store), new DateOnly(2026, 12, 1));
        c.R.GenerateDue();
        var p = Assert.Single(c.R.ListPending());

        c.R.UpdatePending(p.Id, new PendingInvoiceDraft(new DateOnly(2026, 12, 5), "Edited", "Net 15", "",
            new[] { new InvoiceLineDraft("Platform - December 2026", 1, 500), new InvoiceLineDraft("AI usage", 1, 42.5), new InvoiceLineDraft("", 1, 0) }));
        var edited = c.R.GetPending(p.Id);
        Assert.Equal(new[] { 500.0, 42.5 }, edited.Lines.Select(l => l.Amount));
        Assert.All(edited.Lines, l => Assert.True(l.Edited));

        var invoice = c.Store.Invoices.Get(c.R.Approve(p.Id).InvoiceId);
        Assert.Equal((new DateOnly(2026, 12, 5), "Edited", "Net 15", 542.5), (invoice.Date, invoice.Notes, invoice.Term1, invoice.Total));
        Assert.Throws<UserFacingException>(() => c.R.UpdatePending(p.Id, new PendingInvoiceDraft(Today(c), "", "", "", new[] { new InvoiceLineDraft("x", 1, 1) })));
    }

    private static DateOnly Today(Clock c) => c.Day;

    [Fact]
    public void An_edit_needs_a_line_and_a_date()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        Schedule(c, Customer(c.Store), new DateOnly(2026, 12, 1));
        c.R.GenerateDue();
        long id = c.R.ListPending()[0].Id;
        Assert.Throws<UserFacingException>(() => c.R.UpdatePending(id, new PendingInvoiceDraft(c.Day, "", "", "", new[] { new InvoiceLineDraft("", 1, 0) })));
        Assert.Throws<ValidationException>(() => c.R.UpdatePending(id, new PendingInvoiceDraft(null, "", "", "", new[] { new InvoiceLineDraft("x", 1, 1) })));
        Assert.Equal(580.0, c.R.GetPending(id).Total);
    }

    [Fact]
    public void Cancelling_drops_the_date_for_good()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long id = Schedule(c, Customer(c.Store), new DateOnly(2026, 12, 1));
        c.R.GenerateDue();
        c.R.Cancel(c.R.ListPending()[0].Id);

        Assert.Empty(c.R.ListPending());
        Assert.Empty(c.R.GenerateDue().Pending);
        Assert.Empty(c.Store.Invoices.List());
        Assert.Equal(1, Count(c.Store, $"SELECT COUNT(*) FROM recurring_invoice_runs WHERE recurring_id = {id} AND invoice_id IS NULL"));
        Assert.Equal(0, Count(c.Store, "SELECT COUNT(*) FROM pending_invoice_lines"));
    }

    [Fact]
    public void Held_invoices_are_left_out_of_approve_many_but_can_be_approved_alone()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        Schedule(c, Customer(c.Store), new DateOnly(2026, 11, 1));
        c.R.GenerateDue();
        var (nov, dec) = (c.R.ListPending()[0], c.R.ListPending()[1]);
        c.R.Hold(nov.Id);
        Assert.Equal((2, 1), c.R.PendingCount());

        var (approved, problems) = c.R.ApproveMany(new[] { nov.Id, dec.Id });

        Assert.Equal(new DateOnly(2026, 12, 1), Assert.Single(approved).Date);
        Assert.Empty(problems);
        Assert.True(c.R.GetPending(nov.Id).IsHeld);
        c.R.Release(nov.Id);
        Assert.False(c.R.GetPending(nov.Id).IsHeld);
        c.R.Hold(nov.Id);
        c.R.Approve(nov.Id);
        Assert.Equal((0, 0), c.R.PendingCount());
    }

    [Fact]
    public void An_inactive_customer_is_not_approved_and_the_rest_are()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long a = Customer(c.Store, "Active Co"), b = Customer(c.Store, "Leaving Co");
        Schedule(c, a, new DateOnly(2026, 12, 1));
        Schedule(c, b, new DateOnly(2026, 12, 1));
        c.R.GenerateDue();
        c.Store.Database.Run(db => db.Execute("UPDATE customers SET is_active = 0 WHERE id = @b", new { b }));

        var (approved, problems) = c.R.ApproveMany(c.R.ListPending().Select(p => p.Id));

        Assert.Equal("Active Co", Assert.Single(approved).CustomerName);
        Assert.Contains("inactive", Assert.Single(problems));
        Assert.Single(c.R.ListPending());
    }

    [Fact]
    public void Issue_now_is_refused_and_create_for_review_makes_the_draft_early()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long id = Schedule(c, Customer(c.Store), new DateOnly(2027, 1, 1));
        Assert.Contains("needs approval", Assert.Throws<UserFacingException>(() => c.R.Issue(id, new DateOnly(2027, 1, 1))).Message);

        var early = c.R.CreateForReview(id, new DateOnly(2027, 1, 1));

        Assert.Equal(new DateOnly(2027, 1, 1), c.R.GetPending(early.PendingId).InvoiceDate);
        Assert.Equal(new DateOnly(2027, 2, 1), c.R.Get(id).NextDate);
        c.Day = new DateOnly(2027, 1, 2);
        Assert.Empty(c.R.GenerateDue().Pending);
    }

    [Fact]
    public void A_schedule_without_approval_is_unchanged_and_can_be_switched()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long customer = Customer(c.Store);
        long id = Schedule(c, customer, new DateOnly(2026, 11, 1), approval: false);
        var run = c.R.GenerateDue();
        Assert.Equal(2, run.Created.Count);
        Assert.Empty(run.Pending);
        Assert.Throws<UserFacingException>(() => c.R.CreateForReview(id, c.R.Get(id).NextDate!.Value));

        var t = c.R.Get(id);
        c.R.Update(id, new RecurringInvoiceDraft(customer, t.Interval, t.StartDate, t.DayOfMonth, t.EndDate, t.Notes ?? "", t.Term1 ?? "", t.Term2 ?? "",
            true, t.Lines.Select(l => new InvoiceLineDraft(l.Description, l.Quantity, l.Amount)).ToList(), RequireApproval: true));
        Assert.True(c.R.Get(id).RequireApproval);
        c.Day = new DateOnly(2027, 1, 2);
        Assert.Single(c.R.GenerateDue().Pending);
    }

    [Fact]
    public void Deleting_the_schedule_or_the_customer_discards_its_pending_invoices()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long a = Customer(c.Store, "Alpha"), b = Customer(c.Store, "Beta");
        long sa = Schedule(c, a, new DateOnly(2026, 12, 1));
        Schedule(c, b, new DateOnly(2026, 12, 1));
        c.R.GenerateDue();

        Assert.Contains("waiting for approval was discarded", c.R.Delete(sa).Message);
        c.Store.Customers.Delete(b);

        Assert.Empty(c.R.ListPending());
        Assert.Equal(0, Count(c.Store, "SELECT COUNT(*) FROM pending_invoice_lines"));
    }

    [Fact]
    public void A_draft_left_with_an_old_customer_goes_when_that_customer_is_deleted()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long old = Customer(c.Store, "Old Owner LLC"), now = Customer(c.Store, "New Owner LLC");
        long id = Schedule(c, old, new DateOnly(2026, 12, 1));
        c.R.GenerateDue();
        var t = c.R.Get(id);
        c.R.Update(id, new RecurringInvoiceDraft(now, t.Interval, t.StartDate, t.DayOfMonth, t.EndDate, t.Notes ?? "", t.Term1 ?? "", t.Term2 ?? "",
            true, t.Lines.Select(l => new InvoiceLineDraft(l.Description, l.Quantity, l.Amount)).ToList(), RequireApproval: true));
        Assert.Equal(old, Assert.Single(c.R.ListPending()).CustomerId);   // the draft was made for the old customer

        c.Store.Customers.Delete(old);

        Assert.Empty(c.R.ListPending());
        Assert.Equal(0, Count(c.Store, "SELECT COUNT(*) FROM pending_invoice_lines"));
        Assert.Single(c.R.List());
    }

    [Fact]
    public void A_1x_database_opens_with_the_queue_and_keeps_its_own_tables()
    {
        var store = new Store(Fixture.CopyOf("parity.db"), () => new DateOnly(2026, 10, 2));
        store.Database.Run(db =>
        {
            foreach (string t in new[] { "pending_invoices", "pending_invoice_lines" })
                Assert.True(db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type='table' AND name=@t)", new { t }), t);
            Assert.Contains("require_approval", db.Query<string>("SELECT name FROM pragma_table_info('recurring_invoices')"));
        });
        Assert.Empty(store.RecurringInvoices.ListPending());
    }

    // ------------------------------------------------------------------ Stripe: Approve never sends, Approve & Send always does

    private sealed record Env(Clock C, FakeStripeGateway Fake);

    private static Env WithStripe()
    {
        var fake = new FakeStripeGateway();
        var c = new Clock { Day = new DateOnly(2026, 12, 15) };
        c.Store = new Store(Fixture.TempPaths(), () => c.Day, stripe: _ => fake);
        c.Store.Settings.Set(SettingKeys.StripeEnabled, "true");
        c.Store.Stripe.SaveKey("rk_test_51FakeKeyForProfitDjinnTests0000000000");
        return new Env(c, fake);
    }

    private static long LinkedCustomer(Env e, string name, string email)
    {
        long id = e.C.Store.Customers.Create(new CustomerDraft(name, "", "", "", "", "", "", email, "", true)).Id;
        e.C.Store.Stripe.CreateCustomer(id, despiteSimilar: false);
        return id;
    }

    private static int Creates(Env e) => e.Fake.Current.Calls.Count(c => c == "create-invoice");

    [Fact]
    public void Plain_approve_sends_nothing_even_on_an_auto_send_schedule()
    {
        var e = WithStripe();
        long schedule = Schedule(e.C, LinkedCustomer(e, "Harbor Light Dental", "office@example.com"), new DateOnly(2026, 12, 1));
        e.C.Store.Stripe.SetAutoSend(schedule, true);

        var run = e.C.R.GenerateDue();
        Assert.Null(e.C.Store.Stripe.SendIssued(run.Created));   // what start-up does: drafts are not in Created
        e.C.R.Approve(Assert.Single(e.C.R.ListPending()).Id);

        Assert.Equal(0, Creates(e));
        Assert.Single(e.C.Store.Invoices.List());
    }

    [Fact]
    public void Approve_and_send_sends_each_once_without_auto_send()
    {
        var e = WithStripe();
        Schedule(e.C, LinkedCustomer(e, "Harbor Light Dental", "office@example.com"), new DateOnly(2026, 11, 1));
        e.C.R.GenerateDue();

        var (approved, problems) = e.C.R.ApproveMany(e.C.R.ListPending().Select(p => p.Id));
        var notice = e.C.Store.Stripe.SendApproved(approved);

        Assert.Empty(problems);
        Assert.Equal(2, Creates(e));
        Assert.Equal(NoticeKind.Success, notice!.Kind);
        Assert.All(approved, i => Assert.True(e.C.Store.Stripe.InvoiceLink(i.InvoiceId)!.IsOpen));
        Assert.Contains("approved and sent with Stripe", notice.Message);
    }

    [Fact]
    public void A_send_refusal_leaves_the_invoice_approved_and_the_rest_are_sent()
    {
        var e = WithStripe();
        long noEmail = LinkedCustomer(e, "Northfield Book Club", "");
        long notLinked = e.C.Store.Customers.Create(new CustomerDraft("Cedar Ridge Apartments", "", "", "", "", "", "", "manager@example.com", "", true)).Id;
        long fine = LinkedCustomer(e, "Harbor Light Dental", "office@example.com");
        foreach (long c in new[] { noEmail, notLinked, fine }) Schedule(e.C, c, new DateOnly(2026, 12, 1));
        e.C.R.GenerateDue();

        var (approved, _) = e.C.R.ApproveMany(e.C.R.ListPending().Select(p => p.Id));
        var notice = e.C.Store.Stripe.SendApproved(approved)!;

        Assert.Equal(3, approved.Count);
        Assert.Equal(3, e.C.Store.Invoices.List().Count);
        Assert.Equal(1, Creates(e));
        Assert.Equal(NoticeKind.Warning, notice.Kind);
        Assert.Contains("1 invoice approved and sent", notice.Message);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(notice.Message, "was approved but not sent").Count);
    }

    [Fact]
    public void With_stripe_off_approve_and_send_says_nothing_was_sent()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        Schedule(c, Customer(c.Store), new DateOnly(2026, 12, 1));
        c.R.GenerateDue();
        var issued = c.R.Approve(c.R.ListPending()[0].Id);
        Assert.Contains("Stripe is off", c.Store.Stripe.SendApproved(new[] { issued })!.Message);
        Assert.Null(c.Store.Stripe.SendApproved(Array.Empty<IssuedInvoice>()));
    }
}
