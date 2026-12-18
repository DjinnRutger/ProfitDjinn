using Dapper;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;

namespace ProfitDjinn.Tests;

/// <summary>2.14: customer meters and metered lines on recurring invoices.</summary>
public class MeterTests
{
    private sealed class Clock
    {
        public DateOnly Day;
        public Store Store = null!;
        public RecurringInvoiceService R => Store.RecurringInvoices;
        public MeterService M => Store.Meters;
    }

    private static Clock Open(DateOnly day)
    {
        var c = new Clock { Day = day };
        c.Store = new Store(Fixture.TempPaths(), () => c.Day);
        return c;
    }

    private static long Customer(Store s, string name = "Harbor Light Dental") =>
        s.Customers.Create(new CustomerDraft(name, "", "", "", "", "", "", "", "", true)).Id;

    private static long Meter(Clock c, long customer, string desc = "AI usage", double qty = 0, double price = 0.5, string bills = MeterBills.Current) =>
        c.M.Create(new MeterDraft(customer, null, desc, qty, price, bills, true)).Id;

    /// <summary>A fixed $500 platform line and one metered line.</summary>
    private static long Schedule(Clock c, long customer, long meter, DateOnly start, bool approval = false, bool period = false, string desc = "{month} usage") =>
        c.R.Create(new RecurringInvoiceDraft(customer, BillingInterval.Month, start, start.Day, null, "", "", "", true,
            new[] { new InvoiceLineDraft("Platform", 1, 500), new InvoiceLineDraft(desc, 0, 0, BillPeriod: period, MeterId: meter) },
            RequireApproval: approval)).Id;

    private static int Count(Store s, string sql, object? args = null) => s.Database.Run(db => db.ExecuteScalar<int>(sql, args));

    [Fact]
    public void A_months_values_stay_in_that_month_and_reset_to_the_default()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long m = Meter(c, Customer(c.Store), qty: 100, price: 0.5);

        c.M.SetMonth(m, "2026-12", new MeterMonthDraft(240, null, null));

        var dec = c.M.Value(m, "2026-12");
        Assert.Equal((240.0, 120.0, true), (dec.Quantity, dec.Amount, dec.Changed));
        var jan = c.M.Value(m, "2027-01");
        Assert.Equal((100.0, 50.0, false), (jan.Quantity, jan.Amount, jan.Changed));

        c.M.SetMonth(m, "2026-12", new MeterMonthDraft(null, null, 75));   // a total overrides quantity x price
        Assert.Equal(75.0, c.M.Value(m, "2026-12").Amount);

        c.M.ResetMonth(m, "2026-12");
        Assert.Equal(50.0, c.M.Value(m, "2026-12").Amount);
        Assert.Equal(0, Count(c.Store, "SELECT COUNT(*) FROM meter_periods"));
    }

    [Fact]
    public void Each_back_filled_date_bills_its_own_month_in_advance_or_in_arrears()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long cust = Customer(c.Store);
        long advance = Meter(c, cust, "Infrastructure", 1, 40);
        long arrears = Meter(c, cust, "SMS", 0, 0.01, MeterBills.Previous);
        foreach (var (p, n) in new[] { ("2026-09", 1000), ("2026-10", 2000), ("2026-11", 3000) })
            c.M.SetMonth(arrears, p, new MeterMonthDraft(n, null, null));
        c.R.Create(new RecurringInvoiceDraft(cust, BillingInterval.Month, new DateOnly(2026, 10, 1), 1, null, "", "", "", true,
            new[] { new InvoiceLineDraft("Hosting {month}", 0, 0, MeterId: advance), new InvoiceLineDraft("Texts {month}", 0, 0, BillPeriod: true, MeterId: arrears) }));

        var run = c.R.GenerateDue();

        Assert.Equal(3, run.Created.Count);
        var invoices = c.Store.Invoices.List().OrderBy(i => i.Date).Select(i => c.Store.Invoices.Get(i.Id)).ToList();
        Assert.Equal(new[] { "Hosting October", "Texts September" }, invoices[0].Lines.Select(l => l.Description));
        Assert.Equal(new[] { 40.0, 10.0 }, invoices[0].Lines.Select(l => l.Amount));
        Assert.Equal(new[] { 40.0, 20.0 }, invoices[1].Lines.Select(l => l.Amount));
        Assert.Equal(new[] { 40.0, 30.0 }, invoices[2].Lines.Select(l => l.Amount));
        // Service dates of an arrears line are the month it bills, not the invoice's month.
        Assert.Equal((new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30)), (invoices[2].Lines[1].ServiceStart, invoices[2].Lines[1].ServiceEnd));
        Assert.Equal(invoices[2].InvoiceNumber, c.M.Value(arrears, "2026-11").InvoiceNumber);
        Assert.Equal(invoices[0].InvoiceNumber, c.M.Value(advance, "2026-10").InvoiceNumber);
    }

    [Fact]
    public void A_zero_metered_line_is_left_off_and_an_all_zero_date_makes_no_invoice()
    {
        var c = Open(new DateOnly(2026, 11, 15));
        long cust = Customer(c.Store);
        long m = Meter(c, cust, qty: 0);
        Schedule(c, cust, m, new DateOnly(2026, 11, 1));
        long onlyMetered = c.R.Create(new RecurringInvoiceDraft(cust, BillingInterval.Month, new DateOnly(2026, 11, 1), 1, null, "", "", "", true,
            new[] { new InvoiceLineDraft("", 0, 0, MeterId: Meter(c, cust, "Fax", 0, 1)) })).Id;

        var run = c.R.GenerateDue();

        var inv = Assert.Single(run.Created);
        Assert.Equal(new[] { "Platform" }, c.Store.Invoices.Get(inv.InvoiceId).Lines.Select(l => l.Description));
        Assert.Contains(run.Remarks, r => r.StartsWith("Nothing to bill for Harbor Light Dental on Nov 1, 2026"));
        Assert.Equal(new DateOnly(2026, 12, 1), c.R.Get(onlyMetered).NextDate);   // the date is used up
        Assert.Equal("Fax", c.R.Get(onlyMetered).Lines[0].Description);         // blank description took the meter's
        // Issuing early refuses rather than using up a date with nothing on it.
        var ex = Assert.Throws<UserFacingException>(() => c.R.Issue(onlyMetered, new DateOnly(2026, 12, 1)));
        Assert.StartsWith("Nothing to bill on Dec 1, 2026", ex.Message);
        Assert.Equal(new DateOnly(2026, 12, 1), c.R.Get(onlyMetered).NextDate);
    }

    [Fact]
    public void A_billed_month_is_kept_as_billed_and_cannot_change()
    {
        var c = Open(new DateOnly(2026, 11, 15));
        long cust = Customer(c.Store);
        long m = Meter(c, cust, qty: 10, price: 2);
        Schedule(c, cust, m, new DateOnly(2026, 11, 1));
        var inv = Assert.Single(c.R.GenerateDue().Created);

        c.M.Update(m, new MeterDraft(cust, null, "AI usage", 99, 9, MeterBills.Current, true));

        Assert.Equal(520.0, c.Store.Invoices.Get(inv.InvoiceId).Total);
        var nov = c.M.Value(m, "2026-11");
        Assert.Equal((10.0, 20.0, inv.InvoiceNumber), (nov.Quantity, nov.Amount, nov.InvoiceNumber));
        Assert.Equal(891.0, c.M.Value(m, "2026-12").Amount);
        var ex = Assert.Throws<UserFacingException>(() => c.M.SetMonth(m, "2026-11", new MeterMonthDraft(1, null, null)));
        Assert.Contains($"billed on invoice {inv.InvoiceNumber}", ex.Message);
        Assert.Single(c.M.History(m));
        Assert.Throws<UserFacingException>(() => c.M.Delete(m));
    }

    [Fact]
    public void A_meter_month_is_never_billed_twice()
    {
        var c = Open(new DateOnly(2026, 11, 15));
        long cust = Customer(c.Store);
        long m = Meter(c, cust, qty: 1, price: 30);
        long first = Schedule(c, cust, m, new DateOnly(2026, 11, 1));
        // A meter belongs to one schedule.
        var ex = Assert.Throws<ValidationException>(() => Schedule(c, cust, m, new DateOnly(2026, 11, 1)));
        Assert.Contains("already on another recurring invoice", ex.Message);

        c.R.GenerateDue();
        c.R.Delete(first);
        Schedule(c, cust, m, new DateOnly(2026, 11, 1));   // may reuse the freed id: the month is on the meter, not the schedule
        var run = c.R.GenerateDue();

        var inv = Assert.Single(run.Created);
        Assert.Equal(500.0, inv.Total);
        Assert.Contains(run.Remarks, r => r.Contains("for Nov 2026 was left off: that month was already billed on"));
        Assert.Equal(1, Count(c.Store, "SELECT COUNT(*) FROM meter_periods WHERE invoice_id IS NOT NULL"));
    }

    [Fact]
    public void Schedule_totals_use_the_meter_defaults_and_upcoming_uses_the_month()
    {
        var c = Open(new DateOnly(2026, 11, 15));
        long cust = Customer(c.Store);
        long m = Meter(c, cust, qty: 100, price: 0.5);
        long id = Schedule(c, cust, m, new DateOnly(2026, 12, 1));
        c.M.SetMonth(m, "2026-12", new MeterMonthDraft(300, null, null));

        Assert.Equal(550.0, c.R.Get(id).Total);
        Assert.Equal(550.0, c.R.Revenue().Monthly);
        var up = Assert.Single(c.R.Upcoming());
        Assert.Equal(650.0, up.Total);
        Assert.Equal(650.0, c.R.Preview(id, up.Date).Total);
        // Reading never takes a month.
        Assert.Equal(0, Count(c.Store, "SELECT COUNT(*) FROM meter_periods WHERE invoice_id IS NOT NULL OR pending_id IS NOT NULL"));

        c.M.ToggleActive(m);
        Assert.Equal(500.0, c.R.Get(id).Total);
        Assert.Equal(500.0, c.R.Upcoming()[0].Total);
    }

    [Fact]
    public void A_waiting_invoice_follows_the_meter_until_it_is_approved()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long cust = Customer(c.Store);
        long m = Meter(c, cust, qty: 0, price: 0.03);
        Schedule(c, cust, m, new DateOnly(2026, 12, 1), approval: true);
        c.R.GenerateDue();
        var p = Assert.Single(c.R.ListPending());
        Assert.Equal(2, p.Lines.Count);                       // the $0 metered line waits too
        Assert.True(c.M.Value(m, "2026-12").Waiting);

        c.M.SetMonth(m, "2026-12", new MeterMonthDraft(3, null, 100));   // 3 at $33.333...: the form shows $33.33
        p = c.R.GetPending(p.Id);
        Assert.Equal(100.0, p.Lines[1].Amount);
        Assert.True(p.Lines[1].FollowsMeter);

        // Saving the form as shown (the unit price printed to the cent) keeps it following.
        c.R.UpdatePending(p.Id, Draft(p, p.Lines.Select(Row)));
        c.M.SetMonth(m, "2026-12", new MeterMonthDraft(2000, null, null));
        p = c.R.GetPending(p.Id);
        Assert.True(p.Lines[1].FollowsMeter);
        Assert.Equal(60.0, p.Lines[1].Amount);

        var issued = c.R.Approve(p.Id);
        Assert.Equal(560.0, issued.Total);
        var dec = c.M.Value(m, "2026-12");
        Assert.Equal((issued.InvoiceNumber, false), (dec.InvoiceNumber, dec.Waiting));
        c.M.Update(m, new MeterDraft(cust, null, "AI usage", 0, 1, MeterBills.Current, true));
        Assert.Equal(560.0, c.Store.Invoices.Get(issued.InvoiceId).Total);
    }

    [Fact]
    public void A_line_changed_in_the_queue_stops_following_and_a_removed_one_lets_go()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long cust = Customer(c.Store);
        long ai = Meter(c, cust, "AI usage", 10, 1);
        long sms = Meter(c, cust, "SMS", 10, 1);
        c.R.Create(new RecurringInvoiceDraft(cust, BillingInterval.Month, new DateOnly(2026, 12, 1), 1, null, "", "", "", true,
            new[] { new InvoiceLineDraft("AI", 0, 0, MeterId: ai), new InvoiceLineDraft("SMS", 0, 0, MeterId: sms) }, RequireApproval: true));
        c.R.GenerateDue();
        var p = Assert.Single(c.R.ListPending());

        c.R.UpdatePending(p.Id, Draft(p, new[] { new InvoiceLineDraft("AI", 4, 100, MeterId: ai, MeterPeriod: "2026-12") }));
        c.M.SetMonth(ai, "2026-12", new MeterMonthDraft(50, null, null));

        p = c.R.GetPending(p.Id);
        var line = Assert.Single(p.Lines);
        Assert.Equal((100.0, false), (line.Amount, line.FollowsMeter));
        Assert.False(c.M.Value(sms, "2026-12").Waiting);
        Assert.True(c.M.Value(ai, "2026-12").Waiting);

        var issued = c.R.Approve(p.Id);
        Assert.Equal(100.0, issued.Total);
        Assert.Equal(issued.InvoiceNumber, c.M.Value(ai, "2026-12").InvoiceNumber);
        Assert.Null(c.M.Value(sms, "2026-12").InvoiceNumber);
    }

    [Fact]
    public void Approving_leaves_zero_lines_off_and_refuses_when_nothing_is_left()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long cust = Customer(c.Store);
        long m = Meter(c, cust, qty: 0);
        c.R.Create(new RecurringInvoiceDraft(cust, BillingInterval.Month, new DateOnly(2026, 11, 1), 1, null, "", "", "", true,
            new[] { new InvoiceLineDraft("Usage", 0, 0, MeterId: m) }, RequireApproval: true));
        c.R.GenerateDue();
        var pending = c.R.ListPending();
        Assert.Equal(2, pending.Count);

        var ex = Assert.Throws<UserFacingException>(() => c.R.Approve(pending[0].Id));
        Assert.StartsWith("Every line on this invoice is metered and comes to $0", ex.Message);

        c.M.SetMonth(m, "2026-11", new MeterMonthDraft(3, null, null));
        Assert.Equal(1.5, c.R.Approve(pending[0].Id).Total);
        c.R.Cancel(pending[1].Id);
        var dec = c.M.Value(m, "2026-12");
        Assert.False(dec.Waiting || dec.Billed);   // cancelling lets the month go
    }

    [Fact]
    public void Deleting_the_invoice_frees_the_month_and_deletes_clean_up()
    {
        var c = Open(new DateOnly(2026, 11, 15));
        long cust = Customer(c.Store);
        long item = c.Store.Items.Create("AI usage", 0.5, true).Id;
        long m = c.M.Create(new MeterDraft(cust, item, "AI usage", 10, 0.5, MeterBills.Current, true)).Id;
        Schedule(c, cust, m, new DateOnly(2026, 11, 1));
        var inv = Assert.Single(c.R.GenerateDue().Created);

        c.Store.Invoices.Delete(inv.InvoiceId);
        Assert.False(c.M.Value(m, "2026-11").Billed);

        c.Store.Items.Delete(item);
        Assert.Null(c.M.Get(m).ServiceItemId);

        c.Store.Customers.Delete(cust);
        Assert.Equal(0, Count(c.Store, "SELECT COUNT(*) FROM customer_meters"));
        Assert.Equal(0, Count(c.Store, "SELECT COUNT(*) FROM meter_periods"));
    }

    [Fact]
    public void Metered_lines_need_a_monthly_schedule_and_the_customers_own_meter()
    {
        var c = Open(new DateOnly(2026, 11, 15));
        long a = Customer(c.Store);
        long b = Customer(c.Store, "Cedar Ridge Apartments");
        long theirs = Meter(c, b);

        var ex = Assert.Throws<ValidationException>(() => Schedule(c, a, theirs, new DateOnly(2026, 12, 1)));
        Assert.Contains("is a meter of Cedar Ridge Apartments", ex.Message);
        ex = Assert.Throws<ValidationException>(() => c.R.Create(new RecurringInvoiceDraft(b, BillingInterval.Year, new DateOnly(2026, 12, 1), 1, null, "", "", "", true,
            new[] { new InvoiceLineDraft("Usage", 0, 0, MeterId: theirs) })));
        Assert.Contains("monthly schedule", ex.Message);

        // A meter on a schedule cannot be deleted, or moved to another customer.
        Schedule(c, b, theirs, new DateOnly(2026, 12, 1));
        Assert.Throws<UserFacingException>(() => c.M.Delete(theirs));
        Assert.Throws<ValidationException>(() => c.M.Update(theirs, new MeterDraft(a, null, "AI usage", 0, 0.5, MeterBills.Current, true)));
    }

    [Fact]
    public void A_waiting_line_shows_the_meter_rate_and_a_small_price_edit_on_a_big_quantity_sticks()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long cust = Customer(c.Store);
        long ai = Meter(c, cust, "AI usage", 0, 0.02);
        long fax = Meter(c, cust, "Fax pages", 240, 0.035);
        c.R.Create(new RecurringInvoiceDraft(cust, BillingInterval.Month, new DateOnly(2026, 12, 1), 1, null, "", "", "", true,
            new[] { new InvoiceLineDraft("AI", 0, 0, MeterId: ai), new InvoiceLineDraft("Fax", 0, 0, MeterId: fax) }, RequireApproval: true));
        c.R.GenerateDue();
        var p = Assert.Single(c.R.ListPending());
        Assert.Equal((0.0, 0.02), (p.Lines[0].Quantity, p.Lines[0].UnitPrice));   // the rate, not $0.00
        Assert.Equal((240.0, 0.035, 8.4), (p.Lines[1].Quantity, p.Lines[1].UnitPrice, p.Lines[1].Amount));

        // Saved untouched: both still follow (0.035 is printed as 0.035, not rounded to 0.04).
        c.R.UpdatePending(p.Id, Draft(p, p.Lines.Select(Row)));
        p = c.R.GetPending(p.Id);
        Assert.All(p.Lines, l => Assert.True(l.FollowsMeter));

        // 22,400 at 0.02, changed in the queue to 0.024: a $89.60 change must not be taken for rounding.
        c.M.SetMonth(ai, "2026-12", new MeterMonthDraft(22400, null, null));
        p = c.R.GetPending(p.Id);
        Assert.Equal(448.0, p.Lines[0].Amount);
        c.R.UpdatePending(p.Id, Draft(p, new[] { Row(p.Lines[0], "0.024"), Row(p.Lines[1]) }));
        p = c.R.GetPending(p.Id);
        Assert.Equal((537.6, false), (p.Lines[0].Amount, p.Lines[0].FollowsMeter));
        Assert.True(p.Lines[1].FollowsMeter);
        c.M.SetMonth(ai, "2026-12", new MeterMonthDraft(1, null, null));
        Assert.Equal(537.6, c.R.GetPending(p.Id).Lines[0].Amount);
    }

    [Fact]
    public void Meter_prices_stop_at_four_places_and_a_set_total_with_no_quantity_bills_as_one()
    {
        var c = Open(new DateOnly(2026, 12, 15));
        long cust = Customer(c.Store);
        Assert.Throws<ValidationException>(() => c.M.Create(new MeterDraft(cust, null, "Tokens", 0, 0.00002, MeterBills.Current, true)));
        long m = Meter(c, cust, "Tokens", 0, 0.0002);
        Assert.Throws<ValidationException>(() => c.M.SetMonth(m, "2026-12", new MeterMonthDraft(null, 0.00015, null)));
        Assert.Equal("0.0002", MeterPrice.Text(0.0002));
        Assert.Equal("0.035", MeterPrice.Text(0.035));
        Assert.Equal("40.00", MeterPrice.Text(40));

        c.M.SetMonth(m, "2026-12", new MeterMonthDraft(null, null, 145.5));
        var v = c.M.Value(m, "2026-12");
        Assert.Equal((1.0, 145.5, 145.5), (v.Quantity, v.UnitPrice, v.Amount));
    }

    [Fact]
    public void Meters_keep_service_items_on_and_start_off()
    {
        var c = Open(new DateOnly(2026, 11, 15));
        Assert.False(c.M.Enabled);
        c.Store.Settings.Set(SettingKeys.ItemsEnabled, "false");
        Assert.False(c.Store.Items.Enabled);
        c.Store.Settings.Set(SettingKeys.MetersEnabled, "true");
        Assert.True(c.Store.Items.Enabled);
        Assert.True(c.M.Enabled);
    }

    private static PendingInvoiceDraft Draft(PendingInvoice p, IEnumerable<InvoiceLineDraft> lines) =>
        new(p.InvoiceDate, p.Notes ?? "", p.Term1 ?? "", p.Term2 ?? "", lines.ToList());

    /// <summary>A line as the edit form sends it back: the price as printed (metered lines to 4 places), then multiplied out.</summary>
    private static InvoiceLineDraft Row(PendingInvoiceLine l) => Row(l, l.IsMetered ? MeterPrice.Text(l.UnitPrice) : PyMath.JsToFixedText(l.UnitPrice, 2));

    private static InvoiceLineDraft Row(PendingInvoiceLine l, string price) =>
        InvoiceRows.ToDraft(new InvoiceRowInput(l.Description, PyMath.Repr(l.Quantity), price,
            l.ServiceStart, l.ServiceEnd, MeterId: l.MeterId, MeterPeriod: l.MeterPeriod));
}
