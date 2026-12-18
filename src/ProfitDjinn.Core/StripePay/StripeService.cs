using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;

namespace ProfitDjinn.Core.StripePay;

/// <summary>A Stripe payment brought in by a sync.</summary>
public sealed record SyncedPayment(string InvoiceNumber, string CustomerName, double Amount, DateOnly Date);

/// <summary>2.12. An invoice changed here while open in Stripe: Stripe asks for <paramref name="StripeAmount"/>, ProfitDjinn for <paramref name="Due"/>.</summary>
public sealed record ChangedInvoice(long Id, string Number, double StripeAmount, double Due, bool Emailed = true);

/// <summary>What one sync did, and what it could not do.</summary>
public sealed record StripeSyncResult(IReadOnlyList<SyncedPayment> Payments, int FeesRecorded, int MarkedPaidInStripe,
    IReadOnlyList<string> Problems)
{
    public static readonly StripeSyncResult Nothing = new(Array.Empty<SyncedPayment>(), 0, 0, Array.Empty<string>());

    /// <summary>2.12: another sync was already running, so this one did nothing.</summary>
    public static readonly StripeSyncResult Busy = new(Array.Empty<SyncedPayment>(), 0, 0, Array.Empty<string>()) { WasBusy = true };

    public bool WasBusy { get; init; }

    /// <summary>2.12: invoices edited in the Stripe Dashboard and followed to their revision, one sentence each.</summary>
    public IReadOnlyList<string> Revised { get; init; } = Array.Empty<string>();

    /// <summary>2.12: invoices whose lines were changed here while open in Stripe (not sent again yet).</summary>
    public IReadOnlyList<ChangedInvoice> ChangedHere { get; init; } = Array.Empty<ChangedInvoice>();

    /// <summary>The notice to show; null when nothing happened and nothing went wrong.</summary>
    public Notice? Summary()
    {
        var parts = new List<string>();
        if (Payments.Count > 0)
        {
            var names = Payments.Take(3).Select(p => $"{p.InvoiceNumber} {p.CustomerName} ${Fmt.F2(p.Amount)}");
            string more = Payments.Count > 3 ? $", and {Payments.Count - 3} more" : "";
            parts.Add($"{Payments.Count} Stripe {Fmt.Plural(Payments.Count, "payment")} recorded: {string.Join(", ", names)}{more}.");
        }
        if (FeesRecorded == 1) parts.Add("1 Stripe fee recorded as an expense.");
        else if (FeesRecorded > 1) parts.Add($"{FeesRecorded} Stripe fees recorded as expenses.");
        if (MarkedPaidInStripe > 0) parts.Add($"{MarkedPaidInStripe} {Fmt.Plural(MarkedPaidInStripe, "invoice")} paid by hand marked paid in Stripe too.");
        parts.AddRange(Revised);
        parts.AddRange(Problems);
        if (ChangedHere.Count > 0)
            parts.Add((ChangedHere.Count == 1 ? $"1 invoice changed here, not yet updated in Stripe ({ChangedHere[0].Number})."
                    : $"{ChangedHere.Count} invoices changed here, not yet updated in Stripe ({string.Join(", ", ChangedHere.Select(c => c.Number))}).")
                + " Sync with Stripe on the invoice, its customer or the Invoices list sends the new version.");
        if (WasBusy) return Notice.Info("A Stripe sync is already running. Try again in a moment.");
        if (parts.Count == 0) return null;
        string text = string.Join(" ", parts);
        return Problems.Count > 0 || ChangedHere.Count > 0 ? Notice.Warning(text) : Payments.Count > 0 || Revised.Count > 0 ? Notice.Success(text) : Notice.Info(text);
    }
}

/// <summary>Thrown by <see cref="StripeService.SendInvoice"/> when the customer is not linked to a
/// Stripe customer yet: the screen opens the Link to Stripe Customer dialog, then sends again.</summary>
public sealed class StripeCustomerNotLinked : UserFacingException
{
    public long CustomerId { get; }

    public StripeCustomerNotLinked(long customerId, string name)
        : base($"{name} is not linked to a Stripe customer yet. Choose the Stripe customer to bill (or create one), then send again.")
    {
        CustomerId = customerId;
    }
}

/// <summary>
/// 2.10. Stripe pay-online links (docs/stripe-readiness.md). Off by default.
///
/// The rules that keep both sides honest:
/// - Network calls never run inside a database transaction: ask Stripe first, then write the
///   result in one transaction. A Stripe failure leaves ProfitDjinn unchanged.
/// - A Stripe customer is never created or linked without the user choosing it
///   (<see cref="LinkCustomer"/>, <see cref="CreateCustomer"/>); a likely duplicate needs a
///   second, explicit yes.
/// - Payments arrive by <see cref="Sync"/> (a desktop app cannot receive webhooks), recorded
///   through <see cref="InvoiceService.RecordPaymentIn"/> in the same transaction as their link,
///   so a sync never records one twice.
/// - Stripe's fee becomes an expense (vendor "Stripe") when Expenses is on; otherwise it is kept
///   on the link and recorded by the first sync after Expenses is switched on.
/// </summary>
public sealed class StripeService
{
    /// <summary>The customer list is read once per few minutes, not once per dialog.</summary>
    private static readonly TimeSpan CustomerCacheAge = TimeSpan.FromMinutes(5);

    private readonly Database _db;
    private readonly SettingsService _settings;
    private readonly InvoiceService _invoices;
    private readonly Func<DateOnly> _today;
    private readonly Func<string, IStripeGateway> _gatewayFor;
    private readonly object _syncLock = new();
    private IReadOnlyList<StripeCustomerRecord>? _customers;
    private DateTime _customersRead;

    public StripeKeyStore Keys { get; }

    public StripeService(Database db, SettingsService settings, InvoiceService invoices, StripeKeyStore keys,
        Func<DateOnly> today, Func<string, IStripeGateway> gatewayFor)
    {
        _db = db;
        _settings = settings;
        _invoices = invoices;
        Keys = keys;
        _today = today;
        _gatewayFor = gatewayFor;
    }

    // ------------------------------------------------------------------ settings

    /// <summary>The switch in Settings > Payments.</summary>
    public bool SwitchedOn => _settings.GetBool(SettingKeys.StripeEnabled);

    /// <summary>On and a key saved: the screens show Stripe parts only then.</summary>
    public bool Enabled => SwitchedOn && Keys.HasKey;

    public int DaysUntilDue
    {
        get
        {
            double d = _settings.GetNumber(SettingKeys.StripeDaysUntilDue, 30);
            return d is >= 0 and <= 365 ? (int)d : 30;
        }
    }

    public string? LastSync => _settings.Get(SettingKeys.StripeLastSync) is { Length: > 0 } s ? s : null;

    /// <summary>Saves a pasted key and checks it with Stripe. A key Stripe refuses is not kept.</summary>
    public Notice SaveKey(string pasted)
    {
        string? previous = Keys.Load();
        Keys.Save(pasted);
        try
        {
            var check = _gatewayFor(Keys.Load()!).Check();
            _customers = null;
            string mode = StripeKeyStore.Mode(Keys.Load()!) == "live" ? "live" : "test";
            string? before = previous is null ? null : StripeKeyStore.Mode(previous);
            string warn = before is not null && before != mode
                ? $" This is a {mode} key and the previous one was {before}: invoices sent with the old key can no longer be synced."
                : "";
            return mode == "test"
                ? Notice.Warning($"Stripe test key saved and working. Test mode moves no real money; paste a live key when you are ready.{warn}")
                : Notice.Success($"Stripe key saved and working ({check.CustomerCount switch { 0 => "no customers yet", _ => "customers found" }}).{warn}");
        }
        catch (StripeProblem)
        {
            if (previous is null) Keys.Clear(); else Keys.Save(previous);
            throw;
        }
    }

    public Notice ClearKey()
    {
        Keys.Clear();
        _customers = null;
        return Notice.Warning("Stripe key removed from this computer. Invoices already sent stay in Stripe; paste a key again to sync them.");
    }

    public StripeCheck TestConnection() => Gateway().Check();

    // ------------------------------------------------------------------ customers

    public StripeCustomerLink? LinkedCustomer(long customerId) => _db.Run(db => StripeLinks.CustomerLink(db, null, customerId));

    /// <summary>Every Stripe customer, read at most every few minutes unless <paramref name="refresh"/>.</summary>
    public IReadOnlyList<StripeCustomerRecord> StripeCustomers(bool refresh = false)
    {
        if (refresh || _customers is null || DateTime.UtcNow - _customersRead > CustomerCacheAge)
        {
            _customers = Gateway().Customers();
            _customersRead = DateTime.UtcNow;
        }
        return _customers;
    }

    /// <summary>The Stripe customers this customer may already be, strongest first, each marked
    /// with the ProfitDjinn customer it is already linked to, if any.</summary>
    public IReadOnlyList<MatchCandidate> Candidates(long customerId, bool refresh = false)
    {
        var c = LoadCustomer(customerId);
        var all = StripeCustomers(refresh);
        var linked = LinkedIds();
        return CustomerMatch.Rank(c.Name, c.Email, c.Phone, all, take: 6)
            .Select(m => linked.TryGetValue(m.Customer.Id, out long other) && other != customerId ? m with { LinkedToLocalId = other } : m)
            .ToList();
    }

    /// <summary>Every unlinked active customer with its best candidate: the first-time matching table.</summary>
    public IReadOnlyList<(Customer Customer, MatchCandidate? Best)> MatchAll(bool refresh = false)
    {
        var all = StripeCustomers(refresh);
        var linked = LinkedIds();
        var taken = linked.Keys.ToHashSet();
        var customers = _db.Run(db => db.Query<Customer>("SELECT * FROM customers WHERE is_active = 1 ORDER BY name COLLATE NOCASE").ToList());
        var linkedLocal = linked.Values.ToHashSet();
        return customers.Where(c => !linkedLocal.Contains(c.Id))
            .Select(c => (c, CustomerMatch.Rank(c.Name, c.Email, c.Phone, all.Where(s => !taken.Contains(s.Id)), take: 1).FirstOrDefault()))
            .ToList();
    }

    /// <summary>Links the customer to an existing Stripe customer the user chose.</summary>
    public Notice LinkCustomer(long customerId, string stripeCustomerId)
    {
        var c = LoadCustomer(customerId);
        _db.Run(db =>
        {
            if (StripeLinks.CustomerLink(db, null, customerId) is { } existing)
                throw new UserFacingException($"{c.Name} is already linked to Stripe customer {existing.Data.Name} ({existing.StripeId}). Unlink it first to choose another.");
            if (StripeLinks.ByExternal(db, null, stripeCustomerId) is { LocalId: { } other } && other != customerId)
                throw new UserFacingException($"That Stripe customer is already linked to {CustomerName(db, other)}. One Stripe customer can be linked to one ProfitDjinn customer.");
        });
        var gateway = Gateway();
        var s = gateway.Customer(stripeCustomerId);
        gateway.TagCustomer(s.Id, customerId);
        _db.InTransaction((db, tx) => StripeLinks.Insert(db, tx, StripeLinks.Customer, customerId, s.Id,
            new CustomerLinkData(s.Name, s.Email, s.Phone, LiveKey, CreatedByProfitDjinn: false)));
        _customers = null;
        return Notice.Success($"{c.Name} is now linked to Stripe customer {Describe(s)}.");
    }

    /// <summary>
    /// Creates a new Stripe customer from this customer. Refused while a likely or strong
    /// match exists, unless <paramref name="despiteSimilar"/>: the user saw the match and said
    /// create anyway.
    /// </summary>
    public Notice CreateCustomer(long customerId, bool despiteSimilar)
    {
        var c = LoadCustomer(customerId);
        if (LinkedCustomer(customerId) is { } existing)
            throw new UserFacingException($"{c.Name} is already linked to Stripe customer {existing.Data.Name} ({existing.StripeId}).");
        if (!despiteSimilar)
        {
            var close = Candidates(customerId, refresh: true).FirstOrDefault(m => m.Strength >= MatchStrength.Likely);
            if (close is not null)
                throw new UserFacingException($"Stripe already has a similar customer: {Describe(close.Customer)} ({string.Join(", ", close.Reasons).ToLowerInvariant()}). Link to it, or confirm that a new customer is wanted.");
        }
        var s = Gateway().CreateCustomer(c.Name, c.Email ?? "", c.Phone ?? "", customerId, IdempotencyKey("cus", customerId, c.CreatedAt, 0));
        _db.InTransaction((db, tx) => StripeLinks.Insert(db, tx, StripeLinks.Customer, customerId, s.Id,
            new CustomerLinkData(s.Name, s.Email, s.Phone, LiveKey, CreatedByProfitDjinn: true)));
        _customers = null;
        return Notice.Success($"Stripe customer {Describe(s)} created and linked to {c.Name}.");
    }

    public Notice UnlinkCustomer(long customerId) => _db.InTransaction((db, tx) =>
    {
        string name = CustomerName(db, customerId);
        if (StripeLinks.OpenInvoiceNumbers(db, tx, customerId) is { Count: > 0 } open)
            throw new UserFacingException($"{name} has {(open.Count == 1 ? "an invoice" : "invoices")} waiting to be paid in Stripe ({string.Join(", ", open)}). Unlinking now would stop ProfitDjinn seeing {(open.Count == 1 ? "its payment" : "their payments")}. Void {(open.Count == 1 ? "it" : "them")} first.");
        StripeLinks.ForgetCustomer(db, tx, customerId);
        db.Execute("DELETE FROM stripe_auto_send WHERE recurring_id IN (SELECT id FROM recurring_invoices WHERE customer_id = @customerId)", new { customerId }, tx);
        return Notice.Warning($"{name} is no longer linked to a Stripe customer. The Stripe customer itself is unchanged.");
    });

    // ------------------------------------------------------------------ invoices

    public StripeInvoiceLink? InvoiceLink(long invoiceId) => _db.Run(db => StripeLinks.InvoiceLink(db, null, invoiceId));

    /// <summary>
    /// Creates the invoice in Stripe for its balance due, finalizes it and has Stripe email it.
    /// Stripe refuses a pay-online (send_invoice) invoice for a customer with no email, so that is
    /// checked first, reading the Stripe customer fresh in case the email was added there since
    /// linking. The invoice keeps its ProfitDjinn number; Stripe's own number is kept on the link.
    /// </summary>
    /// <param name="email">
    /// 2.15 (review round 2, request 4). False is "Create in Stripe": the invoice is created and
    /// finalized (payable by its link) but not emailed, so it can be checked in the Stripe Dashboard
    /// first. True on an invoice created that way and still open is the later "Send": it emails that
    /// same Stripe invoice (<see cref="SendCreated"/>). The invoice's payment method limits what
    /// Stripe offers (ACH only, Card only: <see cref="StripeMethods"/>).
    /// </param>
    public Notice SendInvoice(long invoiceId, bool email = true)
    {
        var invoice = _invoices.Get(invoiceId);
        if (InvoiceLink(invoiceId) is { IsOpen: true } open)
        {
            if (!email || open.Data.Emailed)
                throw new UserFacingException($"Invoice {invoice.InvoiceNumber} is already {(open.Data.Emailed ? "waiting to be paid" : "created")} in Stripe ({open.Data.Number}).");
            if (open.Data.ChangedHere)
                throw new UserFacingException($"Invoice {invoice.InvoiceNumber} was changed here after it was created in Stripe. Use Sync on the invoice to replace the Stripe copy with this version, then send it.");
            return SendCreated(invoiceId, open);
        }
        var (customer, lines) = PrepareSend(invoice);
        var types = StripeMethods.For(_db.Run(db => PaymentTypeService.InvoiceMethod(db, null, invoiceId)));

        int attempt = _db.Run(db => PriorSends(db, invoiceId));
        // The method types are part of the key: a retry after changing ACH to Card must not reuse the first request's key.
        // So is whether it is emailed: a Create in Stripe after a Create & Send that crashed before
        // its link was saved must not replay the emailed one and store it as not emailed.
        string stamp = invoice.CreatedAt + invoice.InvoiceNumber + (types is null ? "" : "|" + string.Join(",", types)) + (email ? "" : "|nomail");
        var request = new StripeInvoiceRequest(customer.StripeId, lines, DaysUntilDue, invoice.InvoiceNumber, invoiceId,
            SendEmail: email, IdempotencyKey("inv", invoiceId, stamp, attempt), types);
        var sent = Gateway().CreateInvoice(request);

        _db.InTransaction((db, tx) =>
        {
            // A voided earlier copy stays as history, with no local id, so this one can take the link.
            if (StripeLinks.ByLocal(db, tx, StripeLinks.Invoice, invoiceId) is { } old)
                db.Execute("UPDATE external_links SET local_id = NULL WHERE id = @Id", new { old.Id }, tx);
            StripeLinks.Insert(db, tx, StripeLinks.Invoice, invoiceId, sent.Id,
                new InvoiceLinkData(sent.Number, sent.HostedUrl, sent.Status, sent.Livemode, request.SendEmail, lines.Sum(l => l.AmountCents), invoiceId,
                    MethodTypes: types));
        });
        string only = StripeMethods.Describe(types) is { } d ? $" ({d})" : "";
        return email
            ? Notice.Success($"Invoice {invoice.InvoiceNumber} sent with Stripe for ${Fmt.F2(invoice.BalanceDue)}{only}: Stripe emailed it to {customer.Data.Email}.")
            : Notice.Success($"Invoice {invoice.InvoiceNumber} created in Stripe for ${Fmt.F2(invoice.BalanceDue)}{only}, not sent. Check it with Open in Stripe, then use Send with Stripe to email it to {customer.Data.Email}.");
    }

    /// <summary>
    /// 2.15. The card's "Send with Stripe" on an invoice created in Stripe: refuses unless that
    /// invoice is still open, not emailed and not changed here, so a page left open after the copy
    /// was voided, paid or revised never creates and emails a new one (Fable review).
    /// </summary>
    public Notice SendCreatedInvoice(long invoiceId)
    {
        string number = InvoiceNumber(invoiceId);
        if (InvoiceLink(invoiceId) is not { IsOpen: true } open || open.Data.Emailed || open.Data.ChangedHere)
            throw new UserFacingException($"Invoice {number} is no longer waiting in Stripe to be sent, so nothing was sent. Reload the invoice to see where it stands.");
        return SendCreated(invoiceId, open);
    }

    /// <summary>
    /// 2.15. Emails a Stripe invoice that was created without being sent. Its payments are synced
    /// first (it may have been paid by its link, voided or edited in the Dashboard meanwhile); then
    /// every send refusal is checked and Stripe must still ask for exactly what is due here. Only
    /// then is Stripe asked to email it, once (the idempotency key comes from the Stripe invoice).
    /// </summary>
    private Notice SendCreated(long invoiceId, StripeInvoiceLink link)
    {
        if (!Monitor.TryEnter(_syncLock))
            throw new UserFacingException("A Stripe sync is running. Try again in a moment.");
        try
        {
            string number = InvoiceNumber(invoiceId);
            if (link.Data.Livemode != LiveKey)
                throw new UserFacingException($"Invoice {number} was created with a {(link.Data.Livemode ? "live" : "test")} key, and the key saved now is a {(LiveKey ? "live" : "test")} key, so it can't be sent from here.");
            var gateway = Gateway();
            var row = _db.Run(db => StripeLinks.ByLocal(db, null, StripeLinks.Invoice, invoiceId))!;
            var before = SyncInvoice(gateway, row.Id, invoiceId, link.StripeId, link.Data, hops: 0);
            var now = InvoiceLink(invoiceId);
            if (now is not { IsOpen: true } || now.StripeId != link.StripeId || now.Data.ChangedHere)
            {
                var said = new List<string>();
                if (before.Payments.Count > 0) said.Add($"Invoice {number} was paid in Stripe: ${Fmt.F2(before.Payments.Sum(p => p.Amount))} recorded.");
                else if (before.MarkedOutOfBand) said.Add($"Invoice {number} is paid here, so Stripe was told to stop asking for it.");
                if (before.Revised is { } r) said.Add(r);
                if (before.Problem is { } p) said.Add(p);
                if (said.Count == 0) said.Add($"Invoice {number} is {now?.Data.Status ?? "no longer open"} in Stripe.");
                said.Add("Nothing was sent.");
                return Notice.Warning(string.Join(" ", said));
            }
            var invoice = _invoices.Get(invoiceId);
            var (customer, _) = PrepareSend(invoice);   // every refusal, before Stripe emails anything
            var current = gateway.Invoice(link.StripeId);
            if (current.AmountRemainingCents != StripeLines.Cents(invoice.BalanceDue))
                throw new UserFacingException($"Stripe asks for ${Fmt.F2(current.AmountRemainingCents / 100.0)} on invoice {number}, but ${Fmt.F2(invoice.BalanceDue)} is due here. Void it in Stripe and create it again.");
            var sent = gateway.SendInvoice(link.StripeId, IdempotencyKey("send", invoiceId, link.StripeId, 0));
            _db.InTransaction((db, tx) => StripeLinks.Save(db, tx, row.Id, now.Data with { Emailed = true, Status = sent.Status, Url = sent.HostedUrl ?? now.Data.Url }));
            return Notice.Success($"Invoice {number} sent with Stripe: Stripe emailed it to {customer.Data.Email}.");
        }
        finally
        {
            Monitor.Exit(_syncLock);
        }
    }

    /// <summary>
    /// Every refusal of a send, before anything is created in Stripe: shared by
    /// <see cref="SendInvoice"/> and <see cref="PushChanges"/> (which must refuse before it voids).
    /// 2.12: one send path, so a later approval step can sit in front of both.
    /// </summary>
    private (StripeCustomerLink Customer, IReadOnlyList<StripeLine> Lines) PrepareSend(Invoice invoice)
    {
        if (invoice.Paid)
            throw new UserFacingException($"Invoice {invoice.InvoiceNumber} is already paid.");
        if (StripeLines.Cents(invoice.BalanceDue) < 50)
            throw new UserFacingException($"Invoice {invoice.InvoiceNumber} has less than $0.50 due, which Stripe can't collect.");
        var customer = LinkedCustomer(invoice.CustomerId)
            ?? throw new StripeCustomerNotLinked(invoice.CustomerId, invoice.Customer?.Name ?? "This customer");
        if (customer.Data.Livemode != LiveKey)
            throw new UserFacingException($"{invoice.Customer?.Name} was linked to Stripe with a {(customer.Data.Livemode ? "live" : "test")} key, and the key saved now is a {(LiveKey ? "live" : "test")} key. Unlink the customer on their page and link them again.");
        var lines = StripeLines.Map(invoice);
        return (WithEmail(invoice.CustomerId, customer), lines);
    }

    /// <summary>
    /// 2.12. Sends an invoice whose lines were changed here while it was open in Stripe: its
    /// payments are synced first, then (if Stripe still asks for the old version and nothing
    /// refuses the send) the Stripe copy is voided and the invoice sent again through
    /// <see cref="SendInvoice"/>, so Stripe emails the customer a new link. Only ever run after the
    /// user confirms; a background sync never does this. Paid in Stripe meanwhile: the payment is
    /// recorded and nothing is sent.
    /// </summary>
    public Notice PushChanges(long invoiceId)
    {
        if (!Monitor.TryEnter(_syncLock))
            throw new UserFacingException("A Stripe sync is running. Try again in a moment.");
        try
        {
            var invoice = _invoices.Get(invoiceId);
            string number = invoice.InvoiceNumber;
            var link = InvoiceLink(invoiceId);
            if (link is not { IsOpen: true } || !link.Data.ChangedHere)
                throw new UserFacingException($"Invoice {number} has no changes waiting to go to Stripe.");
            if (link.Data.Livemode != LiveKey)
                throw new UserFacingException($"Invoice {number} was sent with a {(link.Data.Livemode ? "live" : "test")} key, and the key saved now is a {(LiveKey ? "live" : "test")} key, so its Stripe copy can't be changed from here.");
            var gateway = Gateway();

            // The customer may have paid the old version: that money comes in first.
            var row = _db.Run(db => StripeLinks.ByLocal(db, null, StripeLinks.Invoice, invoiceId))!;
            var before = SyncInvoice(gateway, row.Id, invoiceId, link.StripeId, link.Data, hops: 0);
            var now = InvoiceLink(invoiceId);
            if (now is not { IsOpen: true } || now.StripeId != link.StripeId)
            {
                var said = new List<string>();
                if (before.Payments.Count > 0)
                    said.Add($"Invoice {number} was paid in Stripe before the change was sent: ${Fmt.F2(before.Payments.Sum(p => p.Amount))} recorded.");
                else if (before.MarkedOutOfBand)
                    said.Add($"Invoice {number} is paid here, so Stripe was told to stop asking for it.");
                if (before.Revised is { } r) said.Add(r);
                if (before.Problem is { } p) said.Add(p);
                if (said.Count == 0) said.Add($"Invoice {number} is {now?.Data.Status ?? "no longer open"} in Stripe.");
                double due = _invoices.Get(invoiceId).BalanceDue;
                said.Add(due > 0 ? $"Nothing was sent again; ${Fmt.F2(due)} is still due here." : "Nothing was sent again.");
                return Notice.Warning(string.Join(" ", said));
            }

            PrepareSend(_invoices.Get(invoiceId));   // any refusal here leaves Stripe untouched
            // 2.15 (Fable review): a new ACH-only or Card-only limit could be refused by Stripe after the
            // void, leaving the customer with no link. That change is done by hand: Void, then Create.
            var types = StripeMethods.For(_db.Run(db => PaymentTypeService.InvoiceMethod(db, null, invoiceId)));
            if (types is not null && !StripeMethods.SameTypes(types, link.Data.MethodTypes))
                return Notice.Warning($"Invoice {number}'s payment method now limits Stripe to {StripeMethods.Describe(types)}, which its Stripe copy does not. Nothing was voided or sent: use Void in Stripe on the invoice, then Create in Stripe again.");

            try
            {
                gateway.Void(link.StripeId);
            }
            catch (UserFacingException e)
            {
                // Most likely paid in the moment between: record it rather than send again.
                var after = SyncInvoice(gateway, row.Id, invoiceId, link.StripeId, link.Data, hops: 0);
                string paid = after.Payments.Count > 0 ? $" ${Fmt.F2(after.Payments.Sum(p => p.Amount))} was paid there and has been recorded." : "";
                return Notice.Warning($"Stripe would not void invoice {number}, so nothing was sent again: {e.Message}{paid}");
            }
            _db.InTransaction((db, tx) => StripeLinks.Save(db, tx, row.Id, link.Data with { Status = "void", Settled = true, RevisionChecked = true }));

            try
            {
                // 2.15: a copy that was created but never emailed is replaced the same way, still not emailed.
                var sent = SendInvoice(invoiceId, email: link.Data.Emailed);
                return Notice.Success($"The old Stripe copy ({link.Data.Number ?? link.StripeId}) was voided. {sent.Message}");
            }
            catch (UserFacingException e)
            {
                return Notice.Warning($"Invoice {number}'s old Stripe copy was voided, but the new version could not be sent: {e.Message} Use Send Again on the invoice.");
            }
        }
        finally
        {
            Monitor.Exit(_syncLock);
        }
    }

    /// <summary>
    /// The link, with the Stripe customer's email. A link saved with no email is read again from
    /// Stripe (the email may have been added in the Dashboard since) and the link updated; still
    /// none, and the send is refused before anything is created.
    /// </summary>
    private StripeCustomerLink WithEmail(long customerId, StripeCustomerLink link)
    {
        if (link.Data.Email.Length > 0) return link;
        var fresh = Gateway().Customer(link.StripeId);
        if (string.IsNullOrWhiteSpace(fresh.Email))
            throw new UserFacingException($"Stripe needs an email address for {(fresh.Name.Length > 0 ? fresh.Name : link.StripeId)} before it can send a pay-online invoice: it emails the invoice and the payment link. Add the email to this customer in your Stripe Dashboard, then send again.");
        var data = link.Data with { Name = fresh.Name, Email = fresh.Email, Phone = fresh.Phone };
        _db.InTransaction((db, tx) =>
        {
            var row = StripeLinks.ByLocal(db, tx, StripeLinks.Customer, customerId)!;
            StripeLinks.Save(db, tx, row.Id, data);
        });
        return link with { Data = data };
    }

    /// <summary>Voids the open Stripe copy, so the invoice can be changed, paid by hand or deleted.</summary>
    public Notice VoidInvoice(long invoiceId)
    {
        var invoice = _invoices.Get(invoiceId);
        var link = InvoiceLink(invoiceId) ?? throw new UserFacingException($"Invoice {invoice.InvoiceNumber} was not sent with Stripe.");
        if (!link.IsOpen)
            throw new UserFacingException($"Invoice {invoice.InvoiceNumber} is {link.Data.Status} in Stripe, so there is nothing to void.");
        var voided = Gateway().Void(link.StripeId);
        _db.InTransaction((db, tx) =>
        {
            var row = StripeLinks.ByLocal(db, tx, StripeLinks.Invoice, invoiceId)!;
            StripeLinks.Save(db, tx, row.Id, StripeLinks.FromJson<InvoiceLinkData>(row) with { Status = voided.Status, Settled = true, RevisionChecked = true });
        });
        return Notice.Warning($"Invoice {invoice.InvoiceNumber} voided in Stripe: the customer can no longer pay it there. It is unchanged in ProfitDjinn.");
    }

    /// <summary>The current payment link. Stripe's hosted link is read fresh, not printed from an old copy.</summary>
    public string? PaymentUrl(long invoiceId)
    {
        // 2.12: changed here since it was sent, the Stripe page asks for the old amount.
        if (InvoiceLink(invoiceId) is not { IsOpen: true, Data.ChangedHere: false } link) return null;
        var current = Gateway().Invoice(link.StripeId);
        _db.InTransaction((db, tx) =>
        {
            var row = StripeLinks.ByLocal(db, tx, StripeLinks.Invoice, invoiceId)!;
            StripeLinks.Save(db, tx, row.Id, StripeLinks.FromJson<InvoiceLinkData>(row) with { Url = current.HostedUrl, Status = current.Status });
        });
        return current.Status == "open" ? current.HostedUrl : null;
    }

    // ------------------------------------------------------------------ recurring

    public bool AutoSend(long recurringId) => _db.Run(db => StripeLinks.AutoSend(db, null, recurringId));

    /// <summary>Turns automatic sending on or off for a schedule. On needs the customer linked first,
    /// so automatic sending never meets an unmatched customer.</summary>
    public void SetAutoSend(long recurringId, bool on) => _db.InTransaction((db, tx) =>
    {
        if (!on)
        {
            db.Execute("DELETE FROM stripe_auto_send WHERE recurring_id = @recurringId", new { recurringId }, tx);
            return;
        }
        long customerId = db.ExecuteScalar<long?>("SELECT customer_id FROM recurring_invoices WHERE id = @recurringId", new { recurringId }, tx)
            ?? throw new UserFacingException("That recurring invoice no longer exists.");
        if (StripeLinks.CustomerLink(db, tx, customerId) is null)
            throw new UserFacingException($"{CustomerName(db, customerId)} is not linked to a Stripe customer yet. Link it on the customer's page (Stripe > Link), then turn this on.");
        db.Execute("INSERT OR IGNORE INTO stripe_auto_send (recurring_id) VALUES (@recurringId)", new { recurringId }, tx);
    });

    /// <summary>Sends the invoices a recurring run just issued, for schedules set to send with
    /// Stripe. Each failure is named; the invoice stays in ProfitDjinn either way.</summary>
    public Notice? SendIssued(IEnumerable<IssuedInvoice> issued)
    {
        if (!Enabled) return null;
        var sent = new List<string>();
        var problems = new List<string>();
        foreach (var i in issued.Where(i => AutoSend(i.RecurringId)))
        {
            try
            {
                SendInvoice(i.InvoiceId);
                sent.Add(i.InvoiceNumber);
            }
            catch (UserFacingException e)
            {
                problems.Add($"Invoice {i.InvoiceNumber} ({i.CustomerName}) was created but not sent with Stripe: {e.Message}");
            }
        }
        if (sent.Count == 0 && problems.Count == 0) return null;
        string text = string.Join(" ", (sent.Count > 0
            ? new[] { $"{sent.Count} recurring {Fmt.Plural(sent.Count, "invoice")} sent with Stripe: {string.Join(", ", sent)}." }
            : Array.Empty<string>()).Concat(problems));
        return problems.Count > 0 ? Notice.Warning(text) : Notice.Info(text);
    }

    /// <summary>
    /// 2.13. Approve &amp; Send: sends each invoice just approved from the Pending Approval queue,
    /// whatever the schedule's auto-send setting (approval is the user's go-ahead; plain Approve
    /// sends nothing). Called after the approval has been saved, so a refusal leaves the invoice
    /// approved and is reported, and the rest are still sent. Each goes through
    /// <see cref="SendInvoice"/>, so every send refusal applies.
    /// </summary>
    public Notice? SendApproved(IEnumerable<IssuedInvoice> approved)
    {
        var list = approved.ToList();
        if (list.Count == 0) return null;
        if (!Enabled)
            return Notice.Warning($"{Plural(list.Count)} approved but not sent: Stripe is off. Turn it on in Settings > Online Payments, then use Create & Send with Stripe on each invoice.");
        var sent = new List<string>();
        var problems = new List<string>();
        foreach (var i in list)
        {
            try
            {
                SendInvoice(i.InvoiceId);
                sent.Add(i.InvoiceNumber);
            }
            catch (UserFacingException e)
            {
                problems.Add($"Invoice {i.InvoiceNumber} ({i.CustomerName}) was approved but not sent with Stripe: {e.Message}");
            }
        }
        var parts = new List<string>();
        if (sent.Count > 0) parts.Add($"{Plural(sent.Count)} approved and sent with Stripe: {string.Join(", ", sent)}.");
        parts.AddRange(problems);
        string text = string.Join(" ", parts);
        return problems.Count > 0 ? Notice.Warning(text) : Notice.Success(text);

        static string Plural(int n) => n == 1 ? "1 invoice" : $"{n} invoices";
    }

    // ------------------------------------------------------------------ sync

    /// <summary>
    /// Brings Stripe's side in: payments on every open (or newly paid) Stripe invoice, their fees,
    /// invoices voided in the Stripe Dashboard, and invoices paid by hand in ProfitDjinn (marked
    /// paid in Stripe so the customer is not reminded). 2.12: an invoice edited in the Stripe
    /// Dashboard (Stripe voids it and issues a revision) is followed to the revision, whose lines
    /// are copied here when that is safe (<see cref="FollowRevision"/>). Safe to run any number of
    /// times; one runs at a time (a second one returns <see cref="StripeSyncResult.Busy"/>). Each
    /// invoice's failure is reported and the rest carry on. Never creates, voids or sends anything
    /// in Stripe except marking an invoice paid by hand as paid there.
    /// </summary>
    /// <param name="only">2.12: sync just these invoices (an invoice's or a customer's Sync button); null for all.</param>
    public StripeSyncResult Sync(IReadOnlyCollection<long>? only = null)
    {
        if (!Enabled) return StripeSyncResult.Nothing;
        if (!Monitor.TryEnter(_syncLock)) return StripeSyncResult.Busy;
        try
        {
            var gateway = Gateway();
            var payments = new List<SyncedPayment>();
            var problems = new List<string>();
            var revised = new List<string>();
            var conflicted = new HashSet<long>();
            int fees = 0, outOfBand = 0;

            foreach (var row in _db.Run(db => StripeLinks.All(db, null, StripeLinks.Invoice)))
            {
                var data = StripeLinks.FromJson<InvoiceLinkData>(row);
                if (row.LocalId is not { } invoiceId) continue;
                if (only is not null && !only.Contains(invoiceId)) continue;
                if (data.Livemode != LiveKey) continue; // sent with the other mode's key; Stripe cannot see it with this one
                // Settled rows are done with, except a void one not yet asked about a revision: an
                // invoice edited in the Dashboard before 2.12 was marked settled and its revision missed.
                bool checkRevision = data.Settled && data.Status == "void" && !data.RevisionChecked;
                if (data.Settled && !checkRevision) continue;
                try
                {
                    var outcome = SyncInvoice(gateway, row.Id, invoiceId, row.ExternalId, data, hops: 0);
                    payments.AddRange(outcome.Payments);
                    if (outcome.MarkedOutOfBand) outOfBand++;
                    if (outcome.Revised is { } r) revised.Add(r);
                    if (outcome.Problem is { } p) problems.Add(p);
                    if (outcome.Conflict) conflicted.Add(invoiceId);
                }
                catch (UserFacingException e)
                {
                    problems.Add($"Stripe sync for {InvoiceNumber(invoiceId)}: {e.Message}");
                }
            }

            try
            {
                fees = RecordFees(gateway);
            }
            catch (UserFacingException e)
            {
                problems.Add($"Stripe fees: {e.Message}");
            }
            if (!_settings.GetBool(SettingKeys.ExpensesEnabled) && PendingFeeCount() > 0)
                problems.Add("Stripe fees are not being recorded because Expenses is off. Switch on Expenses (Settings > Features) and the next sync records them.");

            _settings.Set(SettingKeys.StripeLastSync, DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            return new StripeSyncResult(payments, fees, outOfBand, problems)
            {
                Revised = revised,
                // An invoice edited on both sides is left for the user to compare, not offered for sending.
                ChangedHere = ChangedHereInvoices(only).Where(c => !conflicted.Contains(c.Id)).ToList(),
            };
        }
        finally
        {
            Monitor.Exit(_syncLock);
        }
    }

    /// <summary>2.12. Syncs one customer: their Stripe name, email and phone are read again (so the
    /// customer card's "Stripe's email is..." note is current), then their invoices as <see cref="Sync"/>.</summary>
    public StripeSyncResult SyncCustomer(long customerId)
    {
        if (!Enabled) return StripeSyncResult.Nothing;
        var link = LinkedCustomer(customerId)
            ?? throw new UserFacingException($"{LoadCustomer(customerId).Name} is not linked to a Stripe customer.");
        if (link.Data.Livemode != LiveKey)
            throw new UserFacingException($"{LoadCustomer(customerId).Name} was linked with a {(link.Data.Livemode ? "live" : "test")} key, and the key saved now is a {(LiveKey ? "live" : "test")} key, so Stripe can't be asked about them.");
        var fresh = Gateway().Customer(link.StripeId);
        _db.InTransaction((db, tx) =>
        {
            var row = StripeLinks.ByLocal(db, tx, StripeLinks.Customer, customerId)!;
            StripeLinks.Save(db, tx, row.Id, link.Data with { Name = fresh.Name, Email = fresh.Email, Phone = fresh.Phone });
        });
        _customers = null;
        var ids = _db.Run(db => db.Query<long>("SELECT id FROM invoices WHERE customer_id = @customerId", new { customerId }).ToList());
        return Sync(ids);
    }

    private sealed record InvoiceSyncOutcome(List<SyncedPayment> Payments, bool MarkedOutOfBand, string? Revised = null, string? Problem = null, bool Conflict = false);

    private InvoiceSyncOutcome SyncInvoice(IStripeGateway gateway, long rowId, long invoiceId, string stripeInvoiceId, InvoiceLinkData data, int hops)
    {
        var got = new List<SyncedPayment>();
        var current = gateway.Invoice(stripeInvoiceId);

        // 2.12: edited in the Stripe Dashboard. Stripe voided this copy and issued a revision.
        if (current.Status == "void" && current.LatestRevision is { } revisionId && hops < 10)
        {
            var (newRow, newData, revised, problem) = FollowRevision(gateway, rowId, invoiceId, data, revisionId);
            if (newRow is null) return new InvoiceSyncOutcome(got, false, revised, problem);
            var then = SyncInvoice(gateway, newRow.Value, invoiceId, newData!.Value.StripeId, newData.Value.Data, hops + 1);
            return then with { Revised = revised ?? then.Revised, Problem = problem ?? then.Problem, Conflict = data.ChangedHere || then.Conflict };
        }

        // Only money that moved through Stripe counts: an out-of-band mark has no payment intent.
        var paid = current.Status is "paid" or "open"
            ? gateway.PaidPayments(stripeInvoiceId).Where(p => p.PaymentIntentId is not null && p.AmountPaidCents > 0).ToList()
            : new List<StripeInvoicePaymentRecord>();
        var fresh = _db.Run(db => paid.Where(p => StripeLinks.ByExternal(db, null, p.Id) is null).ToList());
        foreach (var p in fresh)
        {
            long? fee = null;
            try { fee = gateway.Fee(p.PaymentIntentId!); }
            catch (StripeProblem) { /* not settled or not readable yet; the next sync asks again */ }
            var recorded = RecordStripePayment(invoiceId, stripeInvoiceId, p, fee);
            if (recorded is not null) got.Add(recorded);
        }

        bool marked = false;
        string status = current.Status;
        if (status == "open" && fresh.Count == 0)
        {
            bool paidHere = _db.Run(db => db.ExecuteScalar<bool>("SELECT paid FROM invoices WHERE id = @invoiceId", new { invoiceId }));
            if (paidHere)
            {
                status = gateway.MarkPaidOutOfBand(stripeInvoiceId).Status;
                marked = true;
            }
        }

        bool settled = status is "paid" or "void" or "uncollectible";
        _db.InTransaction((db, tx) => StripeLinks.Save(db, tx, rowId, data with
        {
            Status = status,
            Url = current.HostedUrl ?? data.Url,
            PaidOutOfBand = data.PaidOutOfBand || marked,
            Settled = settled,
            // Asked just now: a void invoice with no revision has none to follow.
            RevisionChecked = data.RevisionChecked || status == "void",
        }));
        return new InvoiceSyncOutcome(got, marked);
    }

    /// <summary>
    /// 2.12. Moves the invoice's link from the Stripe invoice that was voided by a Dashboard edit to
    /// the revision that replaced it (following later revisions too), so its payments come in. The
    /// revision's lines are copied onto the invoice only when that leaves ProfitDjinn asking for
    /// exactly what Stripe asks for (no Stripe tax or discount) and the invoice was not changed here
    /// since it was sent; otherwise the lines stay and the result says why. Returns the new link row
    /// (null when there is nothing to follow), what changed, and any problem.
    /// </summary>
    private (long? Row, (string StripeId, InvoiceLinkData Data)? NewLink, string? Revised, string? Problem) FollowRevision(
        IStripeGateway gateway, long rowId, long invoiceId, InvoiceLinkData data, string revisionId)
    {
        var rev = gateway.Invoice(revisionId);
        for (int hop = 0; rev.Status == "void" && rev.LatestRevision is { } next && hop < 10; hop++)
            rev = gateway.Invoice(next);
        string number = InvoiceNumber(invoiceId);
        if (rev.Status is not ("open" or "paid" or "uncollectible"))
        {
            // The revision was voided too: nothing left to collect in Stripe.
            _db.InTransaction((db, tx) => StripeLinks.Save(db, tx, rowId, data with { Status = "void", Settled = true, RevisionChecked = true }));
            return (null, null, null, null);
        }
        if (_db.Run(db => StripeLinks.ByExternal(db, null, rev.Id)) is not null)
        {
            _db.InTransaction((db, tx) => StripeLinks.Save(db, tx, rowId, data with { Status = "void", Settled = true, RevisionChecked = true }));
            return (null, null, null, $"Invoice {number} was edited in Stripe, and its new Stripe invoice {rev.Number} is already linked to another invoice here. Check both in your Stripe Dashboard.");
        }
        var items = gateway.InvoiceLines(rev.Id);

        string? revised = null, problem = null;
        bool changedHere = data.ChangedHere;
        long newRowId = _db.InTransaction((db, tx) =>
        {
            var local = Loader.Invoice(db, invoiceId, tx) ?? throw new UserFacingException($"Invoice {number} no longer exists.");
            string money = $"${Fmt.F2(rev.TotalCents / 100.0)}";
            if (data.ChangedHere)
                problem = $"Invoice {number} was edited both here and in Stripe (Stripe's new invoice {rev.Number}, {money}). Nothing was overwritten: ProfitDjinn keeps its lines. Compare the two, then use Sync with Stripe on the invoice to send this version, or edit it here to match Stripe's.";
            else
            {
                var lines = StripeLines.FromStripe(local, items, out bool unchanged);
                long localDue = StripeLines.Cents(PyMath.Sum(lines.Select(l => l.Amount)) - local.CreditApplied - local.AmountPaid);
                if (unchanged && localDue != rev.TotalCents)
                    problem = $"Invoice {number} was edited in Stripe (now Stripe invoice {rev.Number}): its lines are the same, but Stripe now asks for {money} and ProfitDjinn for ${Fmt.F2(localDue / 100.0)} (Stripe may have added tax or a discount). Check the invoice in your Stripe Dashboard.";
                else if (unchanged)
                    revised = $"Invoice {number} was updated in Stripe (now Stripe invoice {rev.Number}); its lines are the same.";
                else if (localDue != rev.TotalCents || items.Sum(i => i.AmountCents) != rev.TotalCents)
                    problem = $"Invoice {number} was edited in Stripe (now Stripe invoice {rev.Number}, {money}), but its lines there don't come to what ProfitDjinn would ask for (Stripe may have added tax or a discount), so they were not copied. ProfitDjinn still shows the old lines; edit the invoice here to match Stripe.";
                else
                {
                    _invoices.ReplaceLinesIn(db, tx, invoiceId, lines);
                    revised = $"Invoice {number} was edited in Stripe: its lines were copied here (now {money}, Stripe invoice {rev.Number}).";
                }
            }
            // The voided copy stays as history; the revision takes the link.
            db.Execute("UPDATE external_links SET local_id = NULL WHERE id = @rowId", new { rowId }, tx);
            StripeLinks.Save(db, tx, rowId, data with { Status = "void", Settled = true, RevisionChecked = true });
            var newData = new InvoiceLinkData(rev.Number, rev.HostedUrl, rev.Status, rev.Livemode, data.Emailed, rev.TotalCents, invoiceId,
                ChangedHere: changedHere, MethodTypes: data.MethodTypes);
            StripeLinks.Insert(db, tx, StripeLinks.Invoice, invoiceId, rev.Id, newData);
            return StripeLinks.ByLocal(db, tx, StripeLinks.Invoice, invoiceId)!.Id;
        });
        var link = _db.Run(db => StripeLinks.InvoiceLink(db, null, invoiceId))!;
        return (newRowId, (link.StripeId, link.Data), revised, problem);
    }

    /// <summary>2.12. Invoices whose lines were changed here while open in Stripe (Stripe still asks for the old ones).</summary>
    private List<ChangedInvoice> ChangedHereInvoices(IReadOnlyCollection<long>? only)
    {
        var ids = _db.Run(db => StripeLinks.All(db, null, StripeLinks.Invoice)
            .Where(r => r.LocalId is { } id && (only is null || only.Contains(id)))
            .Select(r => (Id: r.LocalId!.Value, Data: StripeLinks.FromJson<InvoiceLinkData>(r)))
            .Where(x => x.Data.Status == "open" && x.Data.ChangedHere && x.Data.Livemode == LiveKey)
            .ToList());
        var changed = new List<ChangedInvoice>();
        foreach (var (id, data) in ids)
        {
            var inv = _invoices.Get(id);
            changed.Add(new ChangedInvoice(id, inv.InvoiceNumber, data.AmountCents / 100.0, inv.BalanceDue, data.Emailed));
        }
        return changed;
    }

    private string InvoiceNumber(long invoiceId) =>
        _db.Run(db => db.ExecuteScalar<string?>("SELECT invoice_number FROM invoices WHERE id = @invoiceId", new { invoiceId })) ?? "an invoice";

    /// <summary>The payment, its link and (when possible) its fee, in one transaction.</summary>
    private SyncedPayment? RecordStripePayment(long invoiceId, string stripeInvoiceId, StripeInvoicePaymentRecord p, long? feeCents) =>
        _db.InTransaction((db, tx) =>
        {
            if (StripeLinks.ByExternal(db, tx, p.Id) is not null) return null; // another sync got there first
            var invoice = Loader.Invoice(db, invoiceId, tx);
            if (invoice is null) return null;
            DateOnly date = p.PaidAtUtc is { } at ? DateOnly.FromDateTime(at.ToLocalTime()) : _today();
            double amount = p.AmountPaidCents / 100.0;
            long? account = DepositAccount(db, tx);
            _invoices.RecordPaymentIn(db, tx, invoiceId, amount, PaymentMethods.Stripe, null, date,
                $"Paid online with Stripe ({stripeInvoiceId})", account, out long? paymentId);
            var link = new PaymentLinkData(stripeInvoiceId, invoiceId, p.PaymentIntentId, p.AmountPaidCents,
                date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), feeCents);
            StripeLinks.Insert(db, tx, StripeLinks.Payment, paymentId, p.Id, link);
            return new SyncedPayment(invoice.InvoiceNumber, invoice.Customer?.Name ?? "", amount, date);
        });

    /// <summary>Asks Stripe for fees not known yet, then records every known fee not yet an expense.</summary>
    private int RecordFees(IStripeGateway gateway)
    {
        foreach (var row in _db.Run(db => StripeLinks.All(db, null, StripeLinks.Payment)))
        {
            var d = StripeLinks.FromJson<PaymentLinkData>(row);
            if (d.FeeCents is not null || d.PaymentIntentId is null) continue;
            long? fee = gateway.Fee(d.PaymentIntentId);
            if (fee is null) continue;
            _db.InTransaction((db, tx) => StripeLinks.Save(db, tx, row.Id, d with { FeeCents = fee }));
        }

        if (!_settings.GetBool(SettingKeys.ExpensesEnabled)) return 0;
        int recorded = 0;
        foreach (var row in _db.Run(db => StripeLinks.All(db, null, StripeLinks.Payment)))
        {
            var d = StripeLinks.FromJson<PaymentLinkData>(row);
            if (d.FeeCents is not > 0 || d.FeeExpenseId is not null) continue;
            _db.InTransaction((db, tx) =>
            {
                var again = StripeLinks.FromJson<PaymentLinkData>(StripeLinks.ByExternal(db, tx, row.ExternalId)!);
                if (again.FeeExpenseId is not null) return;
                long expenseId = RecordFee(db, tx, again, row.ExternalId);
                StripeLinks.Save(db, tx, row.Id, again with { FeeExpenseId = expenseId });
                recorded++;
            });
        }
        return recorded;
    }

    private long RecordFee(SqliteConnection db, SqliteTransaction tx, PaymentLinkData d, string stripePaymentId)
    {
        double amount = d.FeeCents!.Value / 100.0;
        var date = DateOnly.ParseExact(d.PaidOn, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        string number = db.ExecuteScalar<string?>("SELECT invoice_number FROM invoices WHERE id = @LocalInvoiceId", new { d.LocalInvoiceId }, tx) ?? d.InvoiceExternalId;
        string description = $"Stripe fee on {number}";
        long expenseId = db.ExecuteScalar<long>("""
            INSERT INTO expenses (vendor_id, category_id, date, due_date, description, reference, amount, notes, recurring_id, created_at)
            VALUES (@vendor, @category, @date, NULL, @description, @reference, @amount, @notes, NULL, @now);
            SELECT last_insert_rowid();
            """, new
        {
            vendor = StripeVendor(db, tx),
            category = FeeCategory(db, tx),
            date,
            description,
            reference = stripePaymentId,
            amount,
            notes = "Recorded by Sync with Stripe.",
            now = SqlFormat.NowUtc(),
        }, tx);
        long? account = DepositAccount(db, tx);
        long paymentId = ExpenseService.InsertPayment(db, tx, expenseId, amount, PaymentMethods.Other, null, date, "",
            PaidFrom.Business, account, description);
        if (account is not null)
            BankService.LabelAsFee(db, tx, paymentId, expenseId, TxnStatus.Cleared, stripePaymentId, "");
        return expenseId;
    }

    private int PendingFeeCount() => _db.Run(db => StripeLinks.All(db, null, StripeLinks.Payment)
        .Select(StripeLinks.FromJson<PaymentLinkData>)
        .Count(d => d.FeeCents > 0 && d.FeeExpenseId is null));

    // ------------------------------------------------------------------ helpers

    private IStripeGateway Gateway()
    {
        if (!SwitchedOn) throw new UserFacingException("Stripe is off. Switch it on in Settings > Payments.");
        string key = Keys.Load() ?? throw new UserFacingException(
            "No Stripe key is saved on this computer (keys are stored per Windows user). Paste it in Settings > Payments.");
        return _gatewayFor(key);
    }

    private bool LiveKey => Keys.Load() is { } k && StripeKeyStore.Mode(k) == "live";

    private Customer LoadCustomer(long customerId) =>
        _db.Run(db => db.QuerySingleOrDefault<Customer>("SELECT * FROM customers WHERE id = @customerId", new { customerId }))
        ?? throw new UserFacingException("That customer no longer exists. It may have been deleted.");

    private static string CustomerName(SqliteConnection db, long id) =>
        db.ExecuteScalar<string?>("SELECT name FROM customers WHERE id = @id", new { id }) ?? "a deleted customer";

    /// <summary>Stripe customer id to the ProfitDjinn customer it is linked to.</summary>
    private Dictionary<string, long> LinkedIds() => _db.Run(db => StripeLinks.All(db, null, StripeLinks.Customer)
        .Where(r => r.LocalId is not null)
        .ToDictionary(r => r.ExternalId, r => r.LocalId!.Value));

    private static string Describe(StripeCustomerRecord s) =>
        s.Email.Length > 0 ? $"{s.Name} ({s.Email})" : $"{s.Name} ({s.Id})";

    /// <summary>How many earlier Stripe copies (voided) this invoice has had, so a resend gets new idempotency keys.</summary>
    private static int PriorSends(SqliteConnection db, long invoiceId) =>
        StripeLinks.All(db, null, StripeLinks.Invoice).Count(r => StripeLinks.FromJson<InvoiceLinkData>(r).LocalInvoiceId == invoiceId);

    /// <summary>
    /// "pd-&lt;install&gt;-inv-42-&lt;hash&gt;-0". The install id keeps two databases apart; the hash of
    /// the record's creation time (and number) keeps a reused row id apart from the deleted row it
    /// replaced; the attempt keeps a resend after a void apart from the first send.
    /// </summary>
    private string IdempotencyKey(string kind, long id, string? createdAt, int attempt)
    {
        string install = _settings.Get(SettingKeys.StripeInstallId);
        if (install.Length == 0)
        {
            install = Guid.NewGuid().ToString("N")[..12];
            _settings.Set(SettingKeys.StripeInstallId, install);
        }
        string stamp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(createdAt ?? "")))[..10].ToLowerInvariant();
        return $"pd-{install}-{kind}-{id}-{stamp}-{attempt}";
    }

    private long? DepositAccount(SqliteConnection db, SqliteTransaction tx)
    {
        if (!_settings.GetBool(SettingKeys.BankingEnabled)) return null;
        if (!long.TryParse(_settings.Get(SettingKeys.StripeDepositAccountId), NumberStyles.None, CultureInfo.InvariantCulture, out long id)) return null;
        bool active = db.ExecuteScalar<bool?>("SELECT is_active FROM bank_accounts WHERE id = @id", new { id }, tx) ?? false;
        return active ? id : null;
    }

    /// <summary>The chosen fee category; else "Interest &amp; Bank Fees"; else the first category.</summary>
    private long FeeCategory(SqliteConnection db, SqliteTransaction tx)
    {
        if (long.TryParse(_settings.Get(SettingKeys.StripeFeeCategoryId), NumberStyles.None, CultureInfo.InvariantCulture, out long chosen)
            && db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM expense_categories WHERE id = @chosen)", new { chosen }, tx))
            return chosen;
        return db.ExecuteScalar<long?>("SELECT id FROM expense_categories WHERE name = 'Interest & Bank Fees' ORDER BY id LIMIT 1", transaction: tx)
            ?? db.ExecuteScalar<long?>("SELECT id FROM expense_categories ORDER BY is_active DESC, sort_order, id LIMIT 1", transaction: tx)
            ?? throw new UserFacingException("There is no expense category to put Stripe's fees in. Add one under Expenses > Categories.");
    }

    /// <summary>The vendor named "Stripe", created once.</summary>
    private static long StripeVendor(SqliteConnection db, SqliteTransaction tx) =>
        db.ExecuteScalar<long?>("SELECT id FROM vendors WHERE name = 'Stripe' COLLATE NOCASE ORDER BY id LIMIT 1", transaction: tx)
        ?? db.ExecuteScalar<long>("""
            INSERT INTO vendors (name, contact, address, city, state, zip_code, phone, email, default_category_id, notes, is_active, created_at)
            VALUES ('Stripe', '', '', '', '', '', '', '', NULL, 'Created by Sync with Stripe for its processing fees.', 1, @now);
            SELECT last_insert_rowid();
            """, new { now = SqlFormat.NowUtc() }, tx);
}
