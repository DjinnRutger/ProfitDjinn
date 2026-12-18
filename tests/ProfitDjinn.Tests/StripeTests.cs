using Dapper;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Pdf;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Tests;

/// <summary>2.10: Stripe pay-online links, against the fake Stripe. No network, no real key.</summary>
public class StripeTests
{
    private static readonly DateOnly Today = new(2026, 12, 4);

    // A made-up test-mode key: it only has to look like one; the fake never checks it.
    private const string TestKey = "rk_test_51FakeKeyForProfitDjinnTests0000000000";

    private sealed record Env(Store S, FakeStripeGateway Fake, AppPaths Paths);

    private static Env Open(bool on = true, bool expenses = true)
    {
        var paths = Fixture.TempPaths();
        var fake = new FakeStripeGateway();
        var s = new Store(paths, () => Today, stripe: _ => fake);
        if (expenses) s.Settings.Set(SettingKeys.ExpensesEnabled, "true");
        if (on)
        {
            s.Settings.Set(SettingKeys.StripeEnabled, "true");
            s.Stripe.SaveKey(TestKey);
        }
        return new Env(s, fake, paths);
    }

    private static long Customer(Store s, string name = "Maple Street HOA", string email = "board@maplestreet.example", string phone = "402-555-0142") =>
        s.Customers.Create(new CustomerDraft(name, "", "12 Maple St", "Omaha", "NE", "68102", phone, email, "", true)).Id;

    private static long Invoice(Store s, long customer, params InvoiceLineDraft[] lines) =>
        s.Invoices.Create(new InvoiceDraft(customer, s.Invoices.NextNumber(), Today, "", "Due in 30 days", "", false,
            lines.Length > 0 ? lines : new[] { new InvoiceLineDraft("Lawn care", 1, 150) })).Id;

    /// <summary>A customer linked to a Stripe customer that ProfitDjinn created.</summary>
    private static long Linked(Env e, string name = "Maple Street HOA", string email = "board@maplestreet.example")
    {
        long id = Customer(e.S, name, email);
        e.S.Stripe.CreateCustomer(id, despiteSimilar: false);
        return id;
    }

    private static string StripeIdOf(Env e, long invoiceId) => e.S.Stripe.InvoiceLink(invoiceId)!.StripeId;

    private static int Count(Store s, string sql, object? args = null) => s.Database.Run(db => db.ExecuteScalar<int>(sql, args));

    // ------------------------------------------------------------------ off, keys

    [Fact]
    public void Off_by_default_and_sync_asks_stripe_nothing()
    {
        var e = Open(on: false);
        Assert.False(e.S.Stripe.Enabled);
        Assert.Same(StripeSyncResult.Nothing, e.S.Stripe.Sync());
        Assert.Empty(e.Fake.Current.Calls);
        Assert.Equal(0, Count(e.S, "SELECT COUNT(*) FROM settings WHERE \"key\" LIKE 'stripe%'"));
    }

    [Fact]
    public void Key_is_encrypted_outside_the_database_and_never_in_a_setting()
    {
        var e = Open();
        Assert.True(e.S.Stripe.Enabled);
        Assert.Equal(TestKey, e.S.Stripe.Keys.Load());
        Assert.Equal("rk_test_...0000", e.S.Stripe.Keys.Hint());
        byte[] file = File.ReadAllBytes(e.Paths.StripeKeyPath);
        Assert.DoesNotContain("rk_test_", System.Text.Encoding.UTF8.GetString(file));
        Assert.DoesNotContain("rk_test_", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(e.Paths.DatabasePath)));
        Assert.Equal(0, Count(e.S, "SELECT COUNT(*) FROM settings WHERE value LIKE '%rk_test%'"));
    }

    [Theory]
    [InlineData("pk_test_123456789012345678901234", "publishable")]
    [InlineData("not a key", "does not look like")]
    public void Wrong_kinds_of_key_are_refused(string key, string says)
    {
        var e = Open(on: false);
        e.S.Settings.Set(SettingKeys.StripeEnabled, "true");
        var ex = Assert.Throws<UserFacingException>(() => e.S.Stripe.SaveKey(key));
        Assert.Contains(says, ex.Message);
        Assert.False(e.S.Stripe.Keys.HasKey);
    }

    [Fact]
    public void A_key_stripe_refuses_is_not_kept()
    {
        var e = Open();
        e.Fake.SetOffline(true);
        Assert.Throws<StripeProblem>(() => e.S.Stripe.SaveKey("sk_test_AnotherFakeKey000000000000000"));
        Assert.Equal(TestKey, e.S.Stripe.Keys.Load());
    }

    // ------------------------------------------------------------------ customers

    [Fact]
    public void Creating_is_refused_while_a_similar_stripe_customer_exists()
    {
        var e = Open();
        e.Fake.AddCustomer("Smith Plumbing, LLC", "office@smithplumbing.example");
        long id = Customer(e.S, "Smith Plumbng", "");

        var ex = Assert.Throws<UserFacingException>(() => e.S.Stripe.CreateCustomer(id, despiteSimilar: false));
        Assert.Contains("Smith Plumbing, LLC", ex.Message);
        Assert.DoesNotContain("create-customer", e.Fake.Current.Calls);
        Assert.Null(e.S.Stripe.LinkedCustomer(id));

        e.S.Stripe.CreateCustomer(id, despiteSimilar: true);
        Assert.Equal(2, e.Fake.Current.Customers.Count);
        Assert.True(e.S.Stripe.LinkedCustomer(id)!.Data.CreatedByProfitDjinn);
    }

    [Fact]
    public void Linking_tags_the_stripe_customer_and_one_stripe_customer_links_once()
    {
        var e = Open();
        var existing = e.Fake.AddCustomer("Smith Plumbing LLC", "office@smithplumbing.example");
        long a = Customer(e.S, "Smith Plumbing", "office@smithplumbing.example");
        long b = Customer(e.S, "Smith Plumbing (old)", "");

        var top = e.S.Stripe.Candidates(a).First();
        Assert.Equal(existing.Id, top.Customer.Id);
        Assert.Equal(MatchStrength.Strong, top.Strength);

        e.S.Stripe.LinkCustomer(a, existing.Id);
        Assert.Equal(a, e.Fake.Current.Customers.Single().Tag);
        Assert.Equal("office@smithplumbing.example", e.S.Stripe.LinkedCustomer(a)!.Data.Email);

        var forB = e.S.Stripe.Candidates(b).Single(c => c.Customer.Id == existing.Id);
        Assert.Equal(a, forB.LinkedToLocalId);
        var ex = Assert.Throws<UserFacingException>(() => e.S.Stripe.LinkCustomer(b, existing.Id));
        Assert.Contains("already linked to Smith Plumbing", ex.Message);
    }

    [Fact]
    public void Match_all_lists_unlinked_customers_with_their_best_guess()
    {
        var e = Open();
        e.Fake.AddCustomer("Smith Plumbing LLC", "office@smithplumbing.example");
        Customer(e.S, "Smith Plumbing", "office@smithplumbing.example");
        Customer(e.S, "Zed's Bakery", "zed@example.com", "");
        Linked(e, "Already Linked Co", "linked@example.com");

        var rows = e.S.Stripe.MatchAll();
        Assert.Equal(new[] { "Smith Plumbing", "Zed's Bakery" }, rows.Select(r => r.Customer.Name));
        Assert.Equal("Smith Plumbing LLC", rows[0].Best!.Customer.Name);
        Assert.Null(rows[1].Best);
    }

    // ------------------------------------------------------------------ sending

    [Fact]
    public void Sending_needs_a_linked_customer()
    {
        var e = Open();
        long c = Customer(e.S);
        long inv = Invoice(e.S, c);
        var ex = Assert.Throws<StripeCustomerNotLinked>(() => e.S.Stripe.SendInvoice(inv));
        Assert.Equal(c, ex.CustomerId);
        Assert.DoesNotContain("create-invoice", e.Fake.Current.Calls);
    }

    [Fact]
    public void Stripe_asks_for_exactly_the_balance_due()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c,
            new InvoiceLineDraft("Labor", 1.5, 120),
            new InvoiceLineDraft("Parts", 3, 30.30),
            new InvoiceLineDraft("Note only", 1, 0));
        e.S.Invoices.RecordPayment(inv, 50, "check", "1001", Today, "");   // partial, before sending

        var notice = e.S.Stripe.SendInvoice(inv);
        Assert.Contains("emailed it to board@maplestreet.example", notice.Message);

        var sent = e.Fake.Current.Invoices.Single();
        Assert.Equal(new[] { "Labor", "Parts", "Payments received" }, sent.Lines.Select(l => l.Description));
        Assert.Equal(new (decimal?, decimal?)[] { (1.5m, 8000m), (3m, 1010m), (null, null) }, sent.Lines.Select(l => (l.Quantity, l.UnitCents)));
        Assert.Equal(10030, sent.Total);
        Assert.Equal(StripeLines.Cents(e.S.Invoices.Get(inv).BalanceDue), sent.Total);
        Assert.True(sent.Emailed);
        Assert.True(e.S.Stripe.InvoiceLink(inv)!.IsOpen);
    }

    [Fact]
    public void Rounding_each_line_to_cents_is_made_up_by_a_rounding_line()
    {
        var invoice = new Invoice { InvoiceNumber = "INV1", Lines = { new() { Description = "a", Quantity = 1, Amount = 10.004 }, new() { Description = "b", Quantity = 1, Amount = 10.004 } } };
        var lines = StripeLines.Map(invoice);
        Assert.Equal(StripeLines.Cents(invoice.BalanceDue), lines.Sum(l => l.AmountCents));
        Assert.Equal("Rounding", lines[^1].Description);
    }

    [Theory]
    [InlineData(1.5, 60, 4000.0)]          // 1.5 hours at $40, not 1 at $60
    [InlineData(1, 12.34, 1234.0)]
    [InlineData(1.25, 56.9375, 4555.0)]    // $45.55 an hour: the part-cent rounds
    [InlineData(100, 12.5, 12.5)]          // $0.125 each
    [InlineData(3, 80, 2666.6667)]         // a total that does not divide evenly
    [InlineData(2, -20, -1000.0)]          // a discount line
    public void A_line_goes_to_Stripe_with_its_quantity_and_unit_price(double quantity, double amount, double unitCents)
    {
        var invoice = new Invoice { InvoiceNumber = "INV1", Lines = { new() { Description = "Base", Quantity = 1, Amount = 100 }, new() { Description = "Work", Quantity = quantity, Amount = amount } } };
        var line = StripeLines.Map(invoice)[1];
        Assert.Equal("Work", line.Description);
        Assert.Equal((decimal)quantity, line.Quantity);
        Assert.Equal((decimal)unitCents, line.UnitCents);
        Assert.Equal(StripeLines.Cents(amount), line.AmountCents);
        Assert.InRange(line.Quantity!.Value * line.UnitCents!.Value - line.AmountCents, -0.5m, 0.5m);
    }

    [Theory]
    [InlineData(0, "Work")]
    [InlineData(-2, "Work (-2 x $-10.00)")]
    public void A_line_Stripe_cannot_multiply_goes_as_its_total(double quantity, string description)
    {
        var invoice = new Invoice { InvoiceNumber = "INV1", Lines = { new() { Description = "Work", Quantity = quantity, Amount = 20 } } };
        Assert.Equal(new StripeLine(description, 2000), StripeLines.Map(invoice).Single());
    }

    [Theory]
    [InlineData("2026-09-01", "2026-09-30", "Work", "2026-09-01", "2026-09-30")]
    [InlineData("2026-09-15", null, "Work", "2026-09-15", "2026-09-15")]
    [InlineData(null, "2026-09-30", "Work, Service: through 09/30/26", null, null)]   // Stripe needs a start
    [InlineData(null, null, "Work", null, null)]
    public void Service_dates_go_to_Stripe_as_the_period_not_the_description(string? start, string? end, string description, string? wantStart, string? wantEnd)
    {
        static DateOnly? D(string? s) => s is null ? null : DateOnly.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        var invoice = new Invoice { InvoiceNumber = "INV1", Lines = { new() { Description = "Work", Quantity = 1.5, Amount = 60, ServiceStart = D(start), ServiceEnd = D(end) } } };
        var line = StripeLines.Map(invoice).Single();
        Assert.Equal(description, line.Description);
        Assert.Equal((D(wantStart), D(wantEnd)), (line.ServiceStart, line.ServiceEnd));
    }

    [Fact]
    public void Nothing_owed_or_under_fifty_cents_is_not_sent()
    {
        var e = Open();
        long c = Linked(e);
        long tiny = Invoice(e.S, c, new InvoiceLineDraft("Stamp", 1, 0.40));
        Assert.Contains("less than $0.50", Assert.Throws<UserFacingException>(() => e.S.Stripe.SendInvoice(tiny)).Message);
        long paid = Invoice(e.S, c);
        e.S.Invoices.RecordPayment(paid, 150, "cash", null, Today, "");
        Assert.Contains("already paid", Assert.Throws<UserFacingException>(() => e.S.Stripe.SendInvoice(paid)).Message);
    }

    [Fact]
    public void A_customer_without_email_is_refused_until_Stripe_has_one()
    {
        // Real Stripe refuses a send_invoice invoice for a customer with no email (found by StripeLiveTests).
        var e = Open();
        long c = Linked(e, "No Email Co", "");
        long inv = Invoice(e.S, c);
        Assert.Contains("needs an email address", Assert.Throws<UserFacingException>(() => e.S.Stripe.SendInvoice(inv)).Message);
        Assert.Empty(e.Fake.Current.Invoices);
        Assert.Null(e.S.Stripe.InvoiceLink(inv));

        // Added in the Stripe Dashboard: the next send reads it and remembers it.
        e.Fake.SetEmail(e.S.Stripe.LinkedCustomer(c)!.StripeId, "board@noemail.example");
        Assert.Contains("emailed it to board@noemail.example", e.S.Stripe.SendInvoice(inv).Message);
        Assert.True(e.Fake.Current.Invoices.Single().Emailed);
        Assert.Equal("board@noemail.example", e.S.Stripe.LinkedCustomer(c)!.Data.Email);
        Assert.StartsWith("https://invoice.stripe.com/", e.S.Stripe.PaymentUrl(inv));
    }

    [Fact]
    public void A_failed_send_leaves_the_invoice_as_it_was()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.Fake.SetOffline(true);
        Assert.Throws<StripeProblem>(() => e.S.Stripe.SendInvoice(inv));
        Assert.Null(e.S.Stripe.InvoiceLink(inv));
        e.Fake.SetOffline(false);
        e.S.Stripe.SendInvoice(inv);
        Assert.Single(e.Fake.Current.Invoices);
        Assert.Contains("already waiting", Assert.Throws<UserFacingException>(() => e.S.Stripe.SendInvoice(inv)).Message);
    }

    // ------------------------------------------------------------------ guards while open

    [Fact]
    public void Customer_and_delete_are_locked_while_open_in_stripe_and_lines_are_marked_changed()
    {
        var e = Open();
        long c = Linked(e);
        long other = Customer(e.S, "Other Co", "other@example.com");
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        var i = e.S.Invoices.Get(inv);
        InvoiceDraft Edit(long customer, string notes, params InvoiceLineDraft[] lines) =>
            new(customer, i.InvoiceNumber, i.Date, notes, i.Term1 ?? "", i.Term2 ?? "", false, lines);

        e.S.Invoices.Update(inv, Edit(c, "Gate code 1234", new InvoiceLineDraft("Lawn care", 1, 150)));
        Assert.Equal("Gate code 1234", e.S.Invoices.Get(inv).Notes);

        Assert.False(e.S.Stripe.InvoiceLink(inv)!.Data.ChangedHere);   // notes do not go to Stripe

        Assert.Contains("Void it in Stripe first", Assert.Throws<UserFacingException>(() =>
            e.S.Invoices.Update(inv, Edit(other, "", new InvoiceLineDraft("Lawn care", 1, 150)))).Message);
        // 2.12: lines may change; the Stripe copy is marked changed and no pay link is given out.
        var saved = e.S.Invoices.Update(inv, Edit(c, "", new InvoiceLineDraft("Lawn care", 1, 175)));
        Assert.Contains("Stripe still asks for the old amount", saved.Message);
        Assert.True(e.S.Stripe.InvoiceLink(inv)!.Data.ChangedHere);
        Assert.Null(e.S.Stripe.PaymentUrl(inv));
        Assert.Equal(175.0, e.S.Invoices.Get(inv).Total);
        Assert.Throws<UserFacingException>(() => e.S.Invoices.Delete(inv));
        Assert.Throws<UserFacingException>(() => e.S.Invoices.RecordPayment(inv, 100, "check", "1", Today, ""));
        Assert.Throws<UserFacingException>(() => e.S.Customers.Delete(c));
        Assert.Throws<UserFacingException>(() => e.S.Stripe.UnlinkCustomer(c));
        Assert.Throws<UserFacingException>(() => e.S.Invoices.RecordPayment(inv, 150, PaymentMethods.Stripe, null, Today, ""));
    }

    [Fact]
    public void Void_then_change_and_send_again_makes_a_new_stripe_invoice()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        string first = StripeIdOf(e, inv);

        e.S.Stripe.VoidInvoice(inv);
        Assert.Equal("void", e.Fake.Current.Invoices.Single().Status);
        var i = e.S.Invoices.Get(inv);
        e.S.Invoices.Update(inv, new InvoiceDraft(c, i.InvoiceNumber, i.Date, "", "", "", false, new[] { new InvoiceLineDraft("Lawn care", 1, 175) }));

        e.S.Stripe.SendInvoice(inv);
        Assert.NotEqual(first, StripeIdOf(e, inv));
        Assert.Equal(17500, e.Fake.Current.Invoices.Single(x => x.Status == "open").Total);
        Assert.Equal(2, Count(e.S, "SELECT COUNT(*) FROM external_links WHERE entity = 'invoice'"));
    }

    [Fact]
    public void A_voided_invoice_can_be_deleted_and_its_id_reused_safely()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        e.S.Stripe.VoidInvoice(inv);
        e.S.Invoices.Delete(inv);
        Assert.Null(e.S.Stripe.InvoiceLink(inv));

        long again = Invoice(e.S, c);
        Assert.Equal(inv, again); // SQLite reuses the highest freed id
        Assert.Null(e.S.Stripe.InvoiceLink(again));
        e.S.Stripe.SendInvoice(again);
        Assert.Equal(2, e.Fake.Current.Invoices.Count);
    }

    // ------------------------------------------------------------------ sync

    [Fact]
    public void A_stripe_payment_is_recorded_once_with_its_fee_as_an_expense()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        e.Fake.Pay(StripeIdOf(e, inv), feeCents: 465);

        var first = e.S.Stripe.Sync();
        var second = e.S.Stripe.Sync();

        Assert.Single(first.Payments);
        Assert.Equal(1, first.FeesRecorded);
        Assert.Empty(first.Problems);
        Assert.Null(second.Summary());

        var invoice = e.S.Invoices.Get(inv);
        Assert.True(invoice.Paid);
        var payment = Assert.Single(invoice.Payments);
        Assert.Equal(PaymentMethods.Stripe, payment.Method);
        Assert.Equal("Stripe", PaymentMethods.Label(payment.Method));
        Assert.Equal(150, payment.Amount);

        var fee = e.S.Database.Run(db => db.QuerySingle<(double Amount, string Vendor, string Category)>("""
            SELECT e.amount, v.name, c.name FROM expenses e JOIN vendors v ON v.id = e.vendor_id JOIN expense_categories c ON c.id = e.category_id
            """));
        Assert.Equal(4.65, fee.Amount);
        Assert.Equal("Stripe", fee.Vendor);
        Assert.Equal("Interest & Bank Fees", fee.Category);
        Assert.Equal(1, Count(e.S, "SELECT COUNT(*) FROM expense_payments WHERE amount = 4.65"));
        Assert.True(e.S.Stripe.InvoiceLink(inv)!.Data.Settled);
    }

    [Fact]
    public void A_fee_stripe_has_not_settled_yet_is_picked_up_by_a_later_sync()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        var p = e.Fake.Pay(StripeIdOf(e, inv), feeCents: null);

        var first = e.S.Stripe.Sync();
        Assert.Single(first.Payments);
        Assert.Equal(0, first.FeesRecorded);
        Assert.Equal(0, Count(e.S, "SELECT COUNT(*) FROM expenses"));

        e.Fake.SettleFee(p.Id, 465);
        Assert.Equal(1, e.S.Stripe.Sync().FeesRecorded);
        Assert.Equal(1, Count(e.S, "SELECT COUNT(*) FROM expenses"));
        Assert.Single(e.S.Invoices.Get(inv).Payments);
    }

    [Fact]
    public void With_expenses_off_fees_wait_and_are_recorded_once_it_is_on()
    {
        var e = Open(expenses: false);
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        e.Fake.Pay(StripeIdOf(e, inv), feeCents: 465);

        var off = e.S.Stripe.Sync();
        Assert.Contains(off.Problems, p => p.Contains("Expenses is off"));
        Assert.Equal(0, Count(e.S, "SELECT COUNT(*) FROM expenses"));

        e.S.Settings.Set(SettingKeys.ExpensesEnabled, "true");
        Assert.Equal(1, e.S.Stripe.Sync().FeesRecorded);
    }

    [Fact]
    public void Paid_in_full_by_hand_is_marked_paid_in_stripe_without_a_second_payment()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        e.S.Invoices.RecordPayment(inv, 150, "check", "2002", Today, "");

        var result = e.S.Stripe.Sync();
        Assert.Equal(1, result.MarkedPaidInStripe);
        Assert.Empty(result.Payments);
        Assert.Equal("paid", e.Fake.Current.Invoices.Single().Status);
        Assert.Single(e.S.Invoices.Get(inv).Payments);
        Assert.Empty(e.S.Stripe.Sync().Payments);
    }

    [Fact]
    public void A_deleted_stripe_payment_is_not_imported_again()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        e.Fake.Pay(StripeIdOf(e, inv));
        e.S.Stripe.Sync();
        var payment = e.S.Invoices.Get(inv).Payments.Single();

        Assert.Contains("stays paid", e.S.Invoices.DeletePayment(inv, payment.Id).Message);
        e.S.Stripe.Sync();
        Assert.Empty(e.S.Invoices.Get(inv).Payments);
    }

    [Fact]
    public void Voided_in_the_stripe_dashboard_is_noticed_and_unlocks_the_invoice()
    {
        var e = Open();
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        e.Fake.Void(StripeIdOf(e, inv));

        e.S.Stripe.Sync();
        Assert.Equal("void", e.S.Stripe.InvoiceLink(inv)!.Data.Status);
        e.S.Invoices.RecordPayment(inv, 100, "check", "3", Today, ""); // partial is fine now
    }

    [Fact]
    public void Payments_go_to_the_chosen_processor_account_with_the_fee_beside_them()
    {
        var e = Open();
        e.S.Settings.Set(SettingKeys.BankingEnabled, "true");
        long stripeAccount = e.S.Banking.CreateAccount(new AccountDraft("Stripe", AccountKind.Processor, 0, Today, "")).Id;
        e.S.Settings.Set(SettingKeys.StripeDepositAccountId, stripeAccount.ToString());
        long c = Linked(e);
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        e.Fake.Pay(StripeIdOf(e, inv), feeCents: 465);
        e.S.Stripe.Sync();

        var rows = e.S.Database.Run(db => db.Query<(string Kind, double Amount)>(
            "SELECT kind, amount FROM bank_transactions WHERE account_id = @stripeAccount ORDER BY id", new { stripeAccount }).ToList());
        Assert.Equal(new[] { ("customer_payment", 150.0), ("fee", -4.65) }, rows);
    }

    [Fact]
    public void Problems_with_one_invoice_do_not_stop_the_others()
    {
        var e = Open();
        long c = Linked(e);
        long a = Invoice(e.S, c);
        long b = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(a);
        e.S.Stripe.SendInvoice(b);
        e.Fake.Pay(StripeIdOf(e, b));
        // Stripe no longer knows invoice a (as with a key for another account).
        e.Fake.Current.Invoices.RemoveAll(i => i.Id == StripeIdOf(e, a));

        var result = e.S.Stripe.Sync();
        Assert.Single(result.Payments);
        Assert.Single(result.Problems);
        Assert.Equal(NoticeKind.Warning, result.Summary()!.Kind);
    }

    // ------------------------------------------------------------------ recurring

    [Fact]
    public void Recurring_auto_send_needs_a_linked_customer_and_sends_what_was_issued()
    {
        var e = Open();
        long unlinked = Customer(e.S, "Unlinked Co", "u@example.com");
        long linked = Linked(e);
        long draftFor(long customer) => e.S.RecurringInvoices.Create(new RecurringInvoiceDraft(customer, BillingInterval.Month,
            Today, Today.Day, null, "", "", "", true, new[] { new InvoiceLineDraft("Monthly service", 1, 99) })).Id;
        long r1 = draftFor(unlinked);
        long r2 = draftFor(linked);

        Assert.Contains("not linked", Assert.Throws<UserFacingException>(() => e.S.Stripe.SetAutoSend(r1, true)).Message);
        e.S.Stripe.SetAutoSend(r2, true);

        var run = e.S.RecurringInvoices.GenerateDue();
        var notice = e.S.Stripe.SendIssued(run.Created);
        Assert.Equal(2, run.Created.Count);
        Assert.Contains("1 recurring invoice sent with Stripe", notice!.Message);
        Assert.Single(e.Fake.Current.Invoices);
        Assert.Equal(9900, e.Fake.Current.Invoices.Single().Total);
    }

    [Fact]
    public void Deleting_a_schedule_or_unlinking_turns_auto_send_off()
    {
        var e = Open();
        long linked = Linked(e);
        long r = e.S.RecurringInvoices.Create(new RecurringInvoiceDraft(linked, BillingInterval.Month,
            Today.AddMonths(1), 1, null, "", "", "", true, new[] { new InvoiceLineDraft("Monthly service", 1, 99) })).Id;
        e.S.Stripe.SetAutoSend(r, true);
        e.S.Stripe.UnlinkCustomer(linked);
        Assert.False(e.S.Stripe.AutoSend(r));
        Assert.Equal(0, Count(e.S, "SELECT COUNT(*) FROM stripe_auto_send"));
    }

    /// <summary>Stripe's hosted invoice links run to ~150 characters with no spaces: they must wrap,
    /// and the Pay online block must move to a new page rather than run into the footer.</summary>
    [Fact]
    public void The_PDF_prints_a_long_pay_link_and_breaks_the_page_for_it()
    {
        var s = Fixture.FreshStore(Today);
        long c = Customer(s);
        string url = "https://invoice.stripe.com/i/acct_1AbCdEfGhIjKlMnO/test_YWNjdF8xQWJDZEVmR2hJaktsTW5PLF9QcXJTdFV2V3hZejAxMjM0NTY3ODlhYmNkZWZnaGlqa2xtbm9wcXJzdHV2d3h5ejAxMjM0NTY3?s=ap";
        Assert.True(url.Length > 150);

        static int Pages(byte[] pdf)
        {
            Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(pdf), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            return doc.PageCount;
        }

        bool sawBreak = false;
        for (int n = 1; n <= 40; n++)
        {
            long id = Invoice(s, c, Enumerable.Range(1, n).Select(i => new InvoiceLineDraft($"Visit {i}", 1, 10)).ToArray());
            var inv = s.Invoices.Get(id);
            int without = Pages(InvoicePdf.Render(inv, s.Settings.Company()));
            int with = Pages(InvoicePdf.Render(inv, s.Settings.Company(), url));
            Assert.InRange(with, without, without + 1);
            if (with > without) sawBreak = true;
        }
        Assert.True(sawBreak, "No invoice length pushed the Pay online block onto a new page.");
    }
}
