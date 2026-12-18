using Dapper;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Tests;

/// <summary>
/// 2.15 (review round 2): payment types, a customer's preferred type and an invoice's method, item
/// default service dates and the month rule, Create in Stripe / Send, ACH only and Card only, and the
/// Stripe Dashboard links. Stripe is the fake one; no network.
/// </summary>
public class Review215Tests
{
    private static readonly DateOnly Today = new(2026, 12, 4);
    private const string TestKey = "rk_test_51FakeKeyForProfitDjinnTests0000000000";

    private static long Customer(Store s, string name = "Maple Street HOA", string? method = null) =>
        s.Customers.Create(new CustomerDraft(name, "", "12 Maple St", "Omaha", "NE", "68102", "402-555-0142", "board@maplestreet.example", "", true,
            PreferredMethod: method)).Id;

    private static long Invoice(Store s, long customer, string? method = null, double amount = 150) =>
        s.Invoices.Create(new InvoiceDraft(customer, s.Invoices.NextNumber(), Today, "", "", "", false,
            new[] { new InvoiceLineDraft("Lawn care", 1, amount) }, method)).Id;

    // ------------------------------------------------------------------ payment types

    [Fact]
    public void The_starter_types_keep_the_1x_codes_in_the_order_asked_for()
    {
        var s = Fixture.FreshStore(Today);
        var types = s.PaymentTypes.List();
        Assert.Equal(new[] { "cash", "check", "venmo", "ach", "credit_card", "other" }, types.Select(t => t.Code));
        Assert.Equal(new[] { "Cash", "Check", "Venmo", "ACH", "Card", "Other" }, types.Select(t => t.Label));
        Assert.All(types, t => Assert.True(t.IsActive && t.IsStarter));
    }

    [Fact]
    public void Starter_types_are_seeded_once_and_never_come_back()
    {
        var paths = Fixture.TempPaths();
        var s = new Store(paths, () => Today);
        s.PaymentTypes.ToggleActive(s.PaymentTypes.List().Single(t => t.Code == "venmo").Id);
        long zelle = s.PaymentTypes.Create("Zelle").Id;
        var again = new Store(paths, () => Today);
        Assert.Equal(7, again.PaymentTypes.List().Count);
        Assert.False(again.PaymentTypes.List().Single(t => t.Code == "venmo").IsActive);
        Assert.Contains(again.PaymentTypes.List(), t => t.Id == zelle);
    }

    [Fact]
    public void A_new_type_gets_a_code_from_its_label_and_names_must_be_new()
    {
        var s = Fixture.FreshStore(Today);
        long id = s.PaymentTypes.Create("  Wire   Transfer ").Id;
        var t = s.PaymentTypes.List().Single(x => x.Id == id);
        Assert.Equal("wire transfer", t.Code);      // 1.x shows it with str.title(): "Wire Transfer"
        Assert.Equal("Wire Transfer", t.Label);
        Assert.Throws<ValidationException>(() => s.PaymentTypes.Create("wire transfer"));
        Assert.Throws<ValidationException>(() => s.PaymentTypes.Create("Card"));
        Assert.Throws<ValidationException>(() => s.PaymentTypes.Create("Stripe"));
        Assert.Throws<ValidationException>(() => s.PaymentTypes.Create("Account Credit"));
        Assert.Throws<ValidationException>(() => s.PaymentTypes.Create("   "));
    }

    [Fact]
    public void Renaming_keeps_the_code_and_relabels_payments_already_made()
    {
        var s = Fixture.FreshStore(Today);
        long inv = Invoice(s, Customer(s));
        s.Invoices.RecordPayment(inv, 50, "credit_card", null, Today, null);
        Assert.Equal("Card", s.Invoices.Get(inv).Payments.Single().MethodLabel);

        long card = s.PaymentTypes.List().Single(t => t.Code == "credit_card").Id;
        s.PaymentTypes.Rename(card, "Credit or Debit Card");
        var p = s.Invoices.Get(inv).Payments.Single();
        Assert.Equal("credit_card", p.Method);
        Assert.Equal("Credit or Debit Card", p.MethodLabel);
        Assert.Equal("Credit or Debit Card", s.Invoices.Get(inv).PaidVia);
    }

    [Fact]
    public void Built_in_and_used_types_can_only_be_hidden_and_one_must_stay_shown()
    {
        var s = Fixture.FreshStore(Today);
        long cash = s.PaymentTypes.List().Single(t => t.Code == "cash").Id;
        Assert.Throws<UserFacingException>(() => s.PaymentTypes.Delete(cash));

        long zelle = s.PaymentTypes.Create("Zelle").Id;
        long inv = Invoice(s, Customer(s));
        s.Invoices.RecordPayment(inv, 10, "zelle", null, Today, null);
        Assert.Throws<UserFacingException>(() => s.PaymentTypes.Delete(zelle));

        long unused = s.PaymentTypes.Create("Barter").Id;
        s.PaymentTypes.Delete(unused);
        Assert.DoesNotContain(s.PaymentTypes.List(), t => t.Id == unused);

        foreach (var t in s.PaymentTypes.List().Skip(1)) s.PaymentTypes.ToggleActive(t.Id);
        Assert.Single(s.PaymentTypes.Active());
        Assert.Throws<UserFacingException>(() => s.PaymentTypes.ToggleActive(s.PaymentTypes.Active().Single().Id));
    }

    [Fact]
    public void Moving_a_type_changes_its_place_in_the_list()
    {
        var s = Fixture.FreshStore(Today);
        long ach = s.PaymentTypes.List().Single(t => t.Code == "ach").Id;
        s.PaymentTypes.Move(ach, -1);
        s.PaymentTypes.Move(ach, -1);
        Assert.Equal(new[] { "cash", "ach", "check", "venmo", "credit_card", "other" }, s.PaymentTypes.List().Select(t => t.Code));
    }

    [Fact]
    public void An_expense_can_be_paid_with_a_custom_type_and_an_unknown_one_is_refused()
    {
        var s = Fixture.FreshStore(Today);
        s.PaymentTypes.Create("Zelle");
        long cat = s.Categories.Active().First().Id;
        long exp = s.Expenses.Create(new ExpenseDraft(null, cat, Today, null, "Paper", "", 40, "")).Id;
        s.Expenses.RecordPayment(exp, 40, "zelle", null, Today, null);
        Assert.Equal("Zelle", s.Expenses.Get(exp).Payments.Single().MethodLabel);
        long exp2 = s.Expenses.Create(new ExpenseDraft(null, cat, Today, null, "Ink", "", 20, "")).Id;
        Assert.Throws<UserFacingException>(() => s.Expenses.RecordPayment(exp2, 20, "bitcoin", null, Today, null));
    }

    // ------------------------------------------------------------------ preferred and invoice methods

    [Fact]
    public void Record_payment_starts_on_the_invoice_then_the_customer_then_the_first_type()
    {
        var s = Fixture.FreshStore(Today);
        long plain = Customer(s, "Plain Co");
        long venmo = Customer(s, "Venmo Co", "venmo");
        Assert.Equal("cash", s.PaymentTypes.DefaultFor(null, plain));
        Assert.Equal("venmo", s.PaymentTypes.DefaultFor(null, venmo));

        long inv = Invoice(s, venmo);                         // takes the customer's preferred type
        Assert.Equal("venmo", s.PaymentTypes.InvoiceMethod(inv));
        long chosen = Invoice(s, venmo, method: "check");     // chosen on the form
        Assert.Equal("check", s.PaymentTypes.DefaultFor(chosen, venmo));

        // A hidden type is not offered, so the next one in line is used.
        s.PaymentTypes.ToggleActive(s.PaymentTypes.List().Single(t => t.Code == "check").Id);
        Assert.Equal("venmo", s.PaymentTypes.DefaultFor(chosen, venmo));
        Assert.Null(s.PaymentTypes.InvoiceMethod(Invoice(s, plain)));
    }

    [Fact]
    public void A_customer_edit_without_a_method_leaves_the_preference_alone()
    {
        var s = Fixture.FreshStore(Today);
        long c = Customer(s, method: "ach");
        var draft = new CustomerDraft("Maple Street HOA", "", "", "", "", "", "", "board@maplestreet.example", "", true);
        s.Customers.Update(c, draft);
        Assert.Equal("ach", s.PaymentTypes.CustomerPreferred(c));
        s.Customers.Update(c, draft with { PreferredMethod = "check" });
        Assert.Equal("check", s.PaymentTypes.CustomerPreferred(c));
        Assert.Throws<ValidationException>(() => s.Customers.Update(c, draft with { PreferredMethod = "bitcoin" }));
    }

    [Fact]
    public void Deletes_clear_the_side_rows_and_a_reused_id_never_inherits_them()
    {
        var s = Fixture.FreshStore(Today);
        long c = Customer(s, method: "ach");
        long inv = Invoice(s, c);
        s.Invoices.Delete(inv);
        Assert.Equal(0, s.Database.Run(db => db.ExecuteScalar<int>("SELECT COUNT(*) FROM invoice_payment_method")));
        s.Customers.Delete(c);
        Assert.Equal(0, s.Database.Run(db => db.ExecuteScalar<int>("SELECT COUNT(*) FROM customer_payment_pref")));

        // As 1.x would: a delete that leaves the side row behind, then a new customer on the same id.
        long c2 = Customer(s, "Old Co", "venmo");
        s.Database.Run(db => db.Execute("DELETE FROM customers WHERE id = @c2", new { c2 }));
        s.Database.Run(db => db.Execute("""
            INSERT INTO customers (id, name, attn, address, city, state, zip_code, phone, email, notes, is_active, created_at)
            VALUES (@c2, 'New Co', '', '', '', '', '', '', '', '', 1, '2030-01-01 00:00:00')
            """, new { c2 }));
        Assert.Null(s.PaymentTypes.CustomerPreferred(c2));
        Assert.Equal("cash", s.PaymentTypes.DefaultFor(null, c2));
    }

    [Fact]
    public void A_recurring_invoice_takes_the_customers_preferred_type_when_issued()
    {
        var s = Fixture.FreshStore(new DateOnly(2026, 10, 20));
        long c = Customer(s, method: "credit_card");
        long id = s.RecurringInvoices.Create(new RecurringInvoiceDraft(c, BillingInterval.Month, new DateOnly(2026, 11, 1), 1, null, "", "", "", true,
            new[] { new InvoiceLineDraft("Hosting", 1, 50) })).Id;
        var issued = s.RecurringInvoices.Issue(id, new DateOnly(2026, 11, 1));
        Assert.Equal("credit_card", s.PaymentTypes.InvoiceMethod(issued.InvoiceId));
    }

    // ------------------------------------------------------------------ item dates and months

    [Fact]
    public void A_month_is_counted_from_the_invoice_date()
    {
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), ServiceMonth.Range(ServiceMonth.Current, new DateOnly(2026, 12, 18)));
        Assert.Equal((new DateOnly(2025, 12, 1), new DateOnly(2025, 12, 31)), ServiceMonth.Range(ServiceMonth.Previous, new DateOnly(2026, 1, 31)));
        Assert.Equal((new DateOnly(2028, 2, 1), new DateOnly(2028, 2, 29)), ServiceMonth.Range(ServiceMonth.Previous, new DateOnly(2028, 3, 31)));
        Assert.Null(ServiceMonth.Range(ServiceMonth.None, Today));
        Assert.False(ServiceMonth.IsValid("weekly"));
    }

    [Fact]
    public void An_items_default_service_dates_round_trip_and_follow_its_description()
    {
        var s = Fixture.FreshStore(Today);
        long id = s.Items.Create("Hosting", 50, true, ServiceMonth.Previous).Id;
        Assert.Equal(ServiceMonth.Previous, s.Items.Get(id).ServiceDates);
        Assert.Equal(ServiceMonth.Previous, s.Items.Active().Single().ServiceDates);
        s.Items.Update(id, "Hosting", 50, true, ServiceMonth.Current);
        Assert.Equal(ServiceMonth.Current, s.Items.Get(id).ServiceDates);
        Assert.Throws<ValidationException>(() => s.Items.Update(id, "Hosting", 50, true, "weekly"));

        // 1.x renames the item (it knows nothing of the side table): the default no longer applies.
        s.Database.Run(db => db.Execute("UPDATE service_items SET description = 'Web hosting' WHERE id = @id", new { id }));
        Assert.Equal(ServiceMonth.None, s.Items.Get(id).ServiceDates);

        s.Items.Delete(id);
        Assert.Equal(0, s.Database.Run(db => db.ExecuteScalar<int>("SELECT COUNT(*) FROM service_item_dates")));
        Assert.Equal(new[] { "id", "description", "price", "is_active" },
            s.Database.Run(db => db.Query<string>("SELECT name FROM pragma_table_info('service_items')")).ToArray());
    }

    // ------------------------------------------------------------------ Stripe

    private sealed record Env(Store S, FakeStripeGateway Fake);

    private static Env Stripe()
    {
        var fake = new FakeStripeGateway();
        var s = new Store(Fixture.TempPaths(), () => Today, stripe: _ => fake);
        s.Settings.Set(SettingKeys.StripeEnabled, "true");
        s.Stripe.SaveKey(TestKey);
        return new Env(s, fake);
    }

    private static long Linked(Env e, string? method = null)
    {
        long id = Customer(e.S, method: method);
        e.S.Stripe.CreateCustomer(id, despiteSimilar: false);
        return id;
    }

    private static FakeStripeGateway.FakeInvoice InStripe(Env e, long invoiceId) =>
        e.Fake.Current.Invoices.Single(i => i.Id == e.S.Stripe.InvoiceLink(invoiceId)!.StripeId);

    [Fact]
    public void Create_in_Stripe_makes_an_open_invoice_that_is_not_emailed_and_Send_emails_it_once()
    {
        var e = Stripe();
        long inv = Invoice(e.S, Linked(e));
        var created = e.S.Stripe.SendInvoice(inv, email: false);
        Assert.Contains("not sent", created.Message);
        var fi = InStripe(e, inv);
        Assert.Equal("open", fi.Status);
        Assert.False(fi.Emailed);
        Assert.False(fi.AutoAdvance);                          // Stripe will not email it by itself later
        Assert.False(e.S.Stripe.InvoiceLink(inv)!.Data.Emailed);
        Assert.Equal(0, e.Fake.Current.Calls.Count(c => c == "send-invoice"));
        Assert.Throws<UserFacingException>(() => e.S.Stripe.SendInvoice(inv, email: false));

        var sent = e.S.Stripe.SendInvoice(inv);
        Assert.Contains("emailed it to board@maplestreet.example", sent.Message);
        Assert.True(InStripe(e, inv).Emailed);
        Assert.True(e.S.Stripe.InvoiceLink(inv)!.Data.Emailed);
        Assert.Equal(1, e.Fake.Current.Calls.Count(c => c == "send-invoice"));
        Assert.Single(e.Fake.Current.Invoices);
        Assert.Throws<UserFacingException>(() => e.S.Stripe.SendInvoice(inv));
    }

    [Fact]
    public void Paid_by_its_link_before_Send_is_recorded_and_nothing_is_emailed()
    {
        var e = Stripe();
        long inv = Invoice(e.S, Linked(e));
        e.S.Stripe.SendInvoice(inv, email: false);
        e.Fake.Pay(InStripe(e, inv).Id);
        var said = e.S.Stripe.SendInvoice(inv);
        Assert.Contains("Nothing was sent", said.Message);
        Assert.True(e.S.Invoices.Get(inv).Paid);
        Assert.Equal(0, e.Fake.Current.Calls.Count(c => c == "send-invoice"));
    }

    [Fact]
    public void Ach_and_card_invoices_limit_the_Stripe_payment_page()
    {
        var e = Stripe();
        long c = Linked(e, "ach");
        long ach = Invoice(e.S, c);
        long card = Invoice(e.S, c, method: "credit_card");
        long cash = Invoice(e.S, c, method: "cash");
        foreach (var id in new[] { ach, card, cash }) e.S.Stripe.SendInvoice(id);
        Assert.Equal(new[] { "us_bank_account" }, InStripe(e, ach).PaymentMethodTypes);
        Assert.Equal(new[] { "card" }, InStripe(e, card).PaymentMethodTypes);
        Assert.Null(InStripe(e, cash).PaymentMethodTypes);
        Assert.Equal("ACH only", StripeMethods.Describe(e.S.Stripe.InvoiceLink(ach)!.Data.MethodTypes));
        Assert.Throws<InvalidOperationException>(() => e.Fake.Pay(InStripe(e, ach).Id, with: "card"));
        e.Fake.Pay(InStripe(e, ach).Id, with: "us_bank_account");
    }

    [Fact]
    public void A_method_the_Stripe_account_has_not_turned_on_is_refused_before_anything_is_saved()
    {
        var e = Stripe();
        e.Fake.Current.EnabledMethodTypes.Clear();   // in-memory state: the same object
        e.Fake.Current.EnabledMethodTypes.Add("card");
        long inv = Invoice(e.S, Linked(e, "ach"));
        Assert.Throws<StripeProblem>(() => e.S.Stripe.SendInvoice(inv));
        Assert.Null(e.S.Stripe.InvoiceLink(inv));
        Assert.Empty(e.Fake.Current.Invoices);
    }

    [Fact]
    public void Changing_the_method_of_an_open_invoice_marks_it_changed_and_is_redone_by_void_then_create()
    {
        var e = Stripe();
        long c = Linked(e, "ach");
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv, email: false);
        string first = e.S.Stripe.InvoiceLink(inv)!.StripeId;
        var i = e.S.Invoices.Get(inv);
        var draft = new InvoiceDraft(c, i.InvoiceNumber, i.Date, "", "", "", false,
            i.Lines.Select(l => new InvoiceLineDraft(l.Description, l.Quantity, l.Amount)).ToList(), "credit_card");
        e.S.Invoices.Update(inv, draft);
        Assert.True(e.S.Stripe.InvoiceLink(inv)!.Data.ChangedHere);
        Assert.Throws<UserFacingException>(() => e.S.Stripe.SendInvoice(inv));   // Sync replaces it first

        Assert.Contains("Nothing was voided", e.S.Stripe.PushChanges(inv).Message);   // a new limit is not pushed
        e.S.Stripe.VoidInvoice(inv);
        e.S.Stripe.SendInvoice(inv, email: false);
        var now = e.S.Stripe.InvoiceLink(inv)!;
        Assert.NotEqual(first, now.StripeId);
        Assert.False(now.Data.Emailed);
        Assert.Equal(new[] { "card" }, InStripe(e, inv).PaymentMethodTypes);
        Assert.Equal("void", e.Fake.Current.Invoices.Single(x => x.Id == first).Status);

        // The same method again is no change.
        e.S.Invoices.Update(inv, draft);
        Assert.False(e.S.Stripe.InvoiceLink(inv)!.Data.ChangedHere);
    }

    [Fact]
    public void Auto_send_and_approve_and_send_email_with_the_method_limit()
    {
        var e = Stripe();
        long c = Linked(e, "ach");
        long inv = Invoice(e.S, c);
        var said = e.S.Stripe.SendApproved(new[] { new IssuedInvoice(inv, 0, e.S.Invoices.Get(inv).InvoiceNumber, "Maple Street HOA", Today, 150) });
        Assert.Equal(NoticeKind.Success, said!.Kind);
        Assert.True(InStripe(e, inv).Emailed);
        Assert.Equal(new[] { "us_bank_account" }, InStripe(e, inv).PaymentMethodTypes);
    }

    // ------------------------------------------------------------------ Fable review fixes

    [Fact]
    public void A_created_copy_whose_lines_change_is_replaced_still_not_emailed()
    {
        var e = Stripe();
        long c = Linked(e, "ach");
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv, email: false);
        string first = e.S.Stripe.InvoiceLink(inv)!.StripeId;
        var i = e.S.Invoices.Get(inv);
        e.S.Invoices.Update(inv, new InvoiceDraft(c, i.InvoiceNumber, i.Date, "", "", "", false, new[] { new InvoiceLineDraft("Lawn care", 1, 175) }));
        e.S.Stripe.PushChanges(inv);
        var now = e.S.Stripe.InvoiceLink(inv)!;
        Assert.NotEqual(first, now.StripeId);
        Assert.False(now.Data.Emailed);
        Assert.False(InStripe(e, inv).Emailed);
        Assert.Equal(new[] { "us_bank_account" }, InStripe(e, inv).PaymentMethodTypes);
    }

    [Fact]
    public void A_later_Send_refuses_once_the_created_copy_was_voided_and_creates_nothing()
    {
        var e = Stripe();
        long inv = Invoice(e.S, Linked(e));
        e.S.Stripe.SendInvoice(inv, email: false);
        e.Fake.Void(InStripe(e, inv).Id);              // voided in the Dashboard
        e.S.Stripe.Sync();                             // the background sync sees it; the page is not reloaded
        Assert.Throws<UserFacingException>(() => e.S.Stripe.SendCreatedInvoice(inv));
        Assert.Single(e.Fake.Current.Invoices);
        Assert.Equal(0, e.Fake.Current.Calls.Count(c => c == "send-invoice"));
    }

    [Fact]
    public void A_later_Send_after_a_dashboard_revision_sends_nothing()
    {
        var e = Stripe();
        long inv = Invoice(e.S, Linked(e, "ach"));
        e.S.Stripe.SendInvoice(inv, email: false);
        var first = InStripe(e, inv);
        e.Fake.Revise(first.Id, first.Lines.Concat(new[] { new StripeLine("Added in Stripe", 2500) }));
        var said = e.S.Stripe.SendCreatedInvoice(inv);
        Assert.Contains("Nothing was sent", said.Message);
        Assert.Equal(0, e.Fake.Current.Calls.Count(c => c == "send-invoice"));
        // The revision keeps the ACH limit on the card.
        Assert.Equal(new[] { "us_bank_account" }, e.S.Stripe.InvoiceLink(inv)!.Data.MethodTypes);
    }

    [Fact]
    public void Auto_send_to_an_ach_customer_without_ach_reports_once_and_sends_the_rest()
    {
        var e = Stripe();
        e.Fake.Current.EnabledMethodTypes.Remove("us_bank_account");
        long achCust = Linked(e, "ach");
        long other = e.S.Customers.Create(new CustomerDraft("Oak Lane Cafe", "", "", "", "", "", "", "cafe@example.com", "", true)).Id;
        e.S.Stripe.CreateCustomer(other, despiteSimilar: true);
        long r1 = e.S.RecurringInvoices.Create(new RecurringInvoiceDraft(achCust, BillingInterval.Month, Today, Today.Day, null, "", "", "", true,
            new[] { new InvoiceLineDraft("Hosting", 1, 50) })).Id;
        long r2 = e.S.RecurringInvoices.Create(new RecurringInvoiceDraft(other, BillingInterval.Month, Today, Today.Day, null, "", "", "", true,
            new[] { new InvoiceLineDraft("Hosting", 1, 50) })).Id;
        e.S.Stripe.SetAutoSend(r1, true);
        e.S.Stripe.SetAutoSend(r2, true);
        var run = e.S.RecurringInvoices.GenerateDue();
        Assert.Equal(2, run.Created.Count);
        var said = e.S.Stripe.SendIssued(run.Created)!;
        Assert.Equal(NoticeKind.Warning, said.Kind);
        Assert.Single(said.Message.Split("was created but not sent").Skip(1));
        long achInvoice = run.Created.Single(i => i.RecurringId == r1).InvoiceId;
        Assert.Null(e.S.Stripe.InvoiceLink(achInvoice));                     // no link written
        Assert.False(e.S.Invoices.Get(achInvoice).Paid);                     // still issued here
        Assert.NotNull(e.S.Stripe.InvoiceLink(run.Created.Single(i => i.RecurringId == r2).InvoiceId));
        Assert.Single(e.Fake.Current.Invoices);
    }

    [Fact]
    public void A_push_that_would_change_the_method_limit_voids_nothing()
    {
        var e = Stripe();
        long c = Linked(e, "credit_card");
        long inv = Invoice(e.S, c);
        e.S.Stripe.SendInvoice(inv);
        string first = InStripe(e, inv).Id;
        var i = e.S.Invoices.Get(inv);
        e.S.Invoices.Update(inv, new InvoiceDraft(c, i.InvoiceNumber, i.Date, "", "", "", false,
            new[] { new InvoiceLineDraft("Lawn care", 1, 150) }, "ach"));
        var said = e.S.Stripe.PushChanges(inv);
        Assert.Equal(NoticeKind.Warning, said.Kind);
        Assert.Contains("Nothing was voided", said.Message);
        Assert.Equal("open", e.Fake.Current.Invoices.Single(x => x.Id == first).Status);
        Assert.Equal(0, e.Fake.Current.Calls.Count(x => x == "void"));
    }

    [Fact]
    public void Editing_an_older_invoice_without_a_method_does_not_mark_it_changed()
    {
        var e = Stripe();
        long c = Linked(e);
        long inv = Invoice(e.S, c);                           // no preference: no method row
        e.S.Stripe.SendInvoice(inv);
        e.S.PaymentTypes.Move(e.S.PaymentTypes.List().Single(t => t.Code == "ach").Id, -3);   // ACH now first
        e.S.Customers.Update(c, new CustomerDraft("Maple Street HOA", "", "12 Maple St", "Omaha", "NE", "68102", "402-555-0142",
            "board@maplestreet.example", "", true, PreferredMethod: "credit_card"));
        var i = e.S.Invoices.Get(inv);
        var lines = i.Lines.Select(l => new InvoiceLineDraft(l.Description, l.Quantity, l.Amount)).ToList();
        e.S.Invoices.Update(inv, new InvoiceDraft(c, i.InvoiceNumber, i.Date, "New notes", "", "", false, lines));   // the form sends no method
        Assert.False(e.S.Stripe.InvoiceLink(inv)!.Data.ChangedHere);
        e.S.Invoices.Update(inv, new InvoiceDraft(c, i.InvoiceNumber, i.Date, "New notes", "", "", false, lines, "cash"));   // no limit either way
        Assert.False(e.S.Stripe.InvoiceLink(inv)!.Data.ChangedHere);
        e.S.Invoices.Update(inv, new InvoiceDraft(c, i.InvoiceNumber, i.Date, "New notes", "", "", false, lines, "ach"));
        Assert.True(e.S.Stripe.InvoiceLink(inv)!.Data.ChangedHere);
    }

    [Fact]
    public void Dashboard_links_point_at_test_or_live_pages()
    {
        Assert.Equal("https://dashboard.stripe.com/test/invoices/in_123", StripeUrls.Invoice("in_123", live: false));
        Assert.Equal("https://dashboard.stripe.com/invoices/in_123", StripeUrls.Invoice("in_123", live: true));
        Assert.Equal("https://dashboard.stripe.com/test/customers/cus_1", StripeUrls.Customer("cus_1", live: false));
    }
}
