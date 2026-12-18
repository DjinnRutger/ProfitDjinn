using System.Text.Json;

namespace ProfitDjinn.Core.StripePay;

/// <summary>
/// A stand-in Stripe for tests and smoke runs: no network, no real money. It keeps its state in
/// memory, or in a JSON file when given a path (smoke runs: <c>PROFITDJINN_STRIPE_FAKE=1</c>,
/// honoured only with <c>PROFITDJINN_DATA_DIR</c>), so a script can "pay" an invoice by editing
/// the file. It follows the real one's rules that ProfitDjinn relies on: idempotency keys
/// return the first result, a finalized invoice cannot change, out-of-band payments carry no
/// payment intent.
/// </summary>
public sealed class FakeStripeGateway : IStripeGateway
{
    public sealed class State
    {
        public bool Livemode { get; set; }
        public List<FakeCustomer> Customers { get; set; } = new();
        public List<FakeInvoice> Invoices { get; set; } = new();
        public Dictionary<string, string> Idempotency { get; set; } = new();
        public int Next { get; set; } = 1;

        /// <summary>Calls that would have reached Stripe, by name: tests count them.</summary>
        public List<string> Calls { get; set; } = new();

        /// <summary>When set, every call fails as if Stripe could not be reached.</summary>
        public bool Offline { get; set; }

        /// <summary>2.15. The payment methods turned on in the account (Stripe refuses an invoice limited to any other).</summary>
        public List<string> EnabledMethodTypes { get; set; } = new() { "card", "us_bank_account" };
    }

    public sealed class FakeCustomer
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Email { get; set; } = "";
        public string Phone { get; set; } = "";
        public DateTime Created { get; set; }
        public long? Tag { get; set; }
    }

    public sealed class FakeInvoice
    {
        public string Id { get; set; } = "";
        public string Number { get; set; } = "";
        public string Customer { get; set; } = "";
        public string Status { get; set; } = "draft";
        public bool Emailed { get; set; }
        /// <summary>2.15. payment_settings.payment_method_types; null for the account's own choice.</summary>
        public List<string>? PaymentMethodTypes { get; set; }
        /// <summary>2.15. As Stripe: finalizing with auto_advance on would later email it by itself. ProfitDjinn never does.</summary>
        public bool AutoAdvance { get; set; }
        public List<StripeLine> Lines { get; set; } = new();
        public List<FakePayment> Payments { get; set; } = new();

        /// <summary>2.12: the invoice that replaced this one (a Dashboard edit voids the original).</summary>
        public string? LatestRevision { get; set; }

        /// <summary>2.12: tax or discount Stripe adds on top of the lines (a Dashboard edit can add one).</summary>
        public long Adjustment { get; set; }

        public long Total => Lines.Sum(l => l.AmountCents) + Adjustment;
        public long Paid => Payments.Sum(p => p.Amount);
    }

    public sealed class FakePayment
    {
        public string Id { get; set; } = "";
        public long Amount { get; set; }
        public DateTime PaidAt { get; set; }
        public string? PaymentIntent { get; set; }
        public long? Fee { get; set; }
    }

    private readonly string? _path;
    private readonly State _memory;
    private readonly object _lock = new();

    public FakeStripeGateway(State? state = null, string? path = null)
    {
        _path = path;
        _memory = state ?? new State();
    }

    /// <summary>The state, read fresh from the file when there is one.</summary>
    public State Current => Load();

    // ------------------------------------------------------------------ test helpers

    public FakeCustomer AddCustomer(string name, string email = "", string phone = "", long? tag = null) => Change(s =>
    {
        var c = new FakeCustomer { Id = $"cus_fake{s.Next++}", Name = name, Email = email, Phone = phone, Created = DateTime.UtcNow, Tag = tag };
        s.Customers.Add(c);
        return c;
    });

    /// <summary>The customer pays the invoice's remaining amount online.</summary>
    public FakePayment Pay(string invoiceId, long? feeCents = 59, long? amountCents = null, string? with = null) => Change(s =>
    {
        var i = s.Invoices.Single(x => x.Id == invoiceId);
        if (i.Status != "open") throw new InvalidOperationException($"Fake invoice {invoiceId} is {i.Status}.");
        // 2.15: the payment page offers only the invoice's methods.
        if (with is not null && i.PaymentMethodTypes is { } allowed && !allowed.Contains(with))
            throw new InvalidOperationException($"Fake invoice {invoiceId} accepts only {string.Join(", ", allowed)}, not {with}.");
        var p = new FakePayment
        {
            Id = $"inpay_fake{s.Next++}",
            Amount = amountCents ?? i.Total - i.Paid,
            PaidAt = DateTime.UtcNow,
            PaymentIntent = $"pi_fake{s.Next++}",
            Fee = feeCents,
        };
        i.Payments.Add(p);
        if (i.Paid >= i.Total) i.Status = "paid";
        return p;
    });

    /// <summary>Stripe settles a fee that was not known yet.</summary>
    public void SettleFee(string paymentId, long feeCents) => Change(s =>
    {
        s.Invoices.SelectMany(i => i.Payments).Single(p => p.Id == paymentId).Fee = feeCents;
        return 0;
    });

    /// <summary>
    /// 2.12. As if the invoice were edited in the Stripe Dashboard ("Edit invoice", then "Update
    /// invoice"): Stripe makes a new invoice with the edited lines, finalizes it and voids the
    /// original, which (with every earlier version) then points at the new one.
    /// </summary>
    public FakeInvoice Revise(string invoiceId, IEnumerable<StripeLine> lines, long adjustmentCents = 0) => Change(s =>
    {
        var old = s.Invoices.Single(x => x.Id == invoiceId);
        if (old.Status != "open") throw new InvalidOperationException($"Fake invoice {invoiceId} is {old.Status}; Stripe revises only open invoices.");
        var rev = new FakeInvoice
        {
            Id = $"in_fake{s.Next++}",
            Number = $"{old.Number}-R",
            Customer = old.Customer,
            Lines = lines.ToList(),
            Status = "open",
            Emailed = old.Emailed,
            Adjustment = adjustmentCents,
        };
        s.Invoices.Add(rev);
        old.Status = "void";
        foreach (var i in s.Invoices.Where(i => i.Id == old.Id || i.LatestRevision == old.Id)) i.LatestRevision = rev.Id;
        return rev;
    });

    /// <summary>As if the email were changed in the Stripe Dashboard.</summary>
    public void SetEmail(string customerId, string email) => Change(s => { FindCustomer(s, customerId).Email = email; return 0; });

    public void SetOffline(bool offline) => Change(s => { s.Offline = offline; return 0; });

    // ------------------------------------------------------------------ IStripeGateway

    public StripeCheck Check() => Change(s => { Log(s, "check"); return new StripeCheck(s.Livemode, Math.Min(1, s.Customers.Count)); });

    public IReadOnlyList<StripeCustomerRecord> Customers() => Change(s =>
    {
        Log(s, "customers");
        return (IReadOnlyList<StripeCustomerRecord>)s.Customers.Select(ToRecord).ToList();
    });

    public StripeCustomerRecord Customer(string id) => Change(s => { Log(s, "customer"); return ToRecord(FindCustomer(s, id)); });

    public StripeCustomerRecord CreateCustomer(string name, string email, string phone, long localId, string idempotencyKey) => Change(s =>
    {
        Log(s, "create-customer");
        if (s.Idempotency.TryGetValue(idempotencyKey, out var done)) return ToRecord(FindCustomer(s, done));
        var c = new FakeCustomer { Id = $"cus_fake{s.Next++}", Name = name, Email = email, Phone = phone, Created = DateTime.UtcNow, Tag = localId };
        s.Customers.Add(c);
        s.Idempotency[idempotencyKey] = c.Id;
        return ToRecord(c);
    });

    public void TagCustomer(string id, long localId) => Change(s => { Log(s, "tag-customer"); FindCustomer(s, id).Tag = localId; return 0; });

    public StripeInvoiceRecord CreateInvoice(StripeInvoiceRequest r) => Change(s =>
    {
        Log(s, "create-invoice");
        string key = r.IdempotencyBase + "-create";
        if (s.Idempotency.TryGetValue(key, out var done)) return ToRecord(s, FindInvoice(s, done));
        // As Stripe: a send_invoice invoice needs a customer email.
        if (string.IsNullOrWhiteSpace(FindCustomer(s, r.CustomerId).Email))
            throw new StripeProblem("Stripe could not create the Stripe invoice. Stripe said: The customer needs a valid email when `collection_method=send_invoice`.");
        // 2.15: as Stripe, a payment method type the account has not turned on is refused before anything is made.
        if (r.PaymentMethodTypes?.FirstOrDefault(t => !s.EnabledMethodTypes.Contains(t)) is { } off)
            throw new StripeProblem($"Stripe could not create the Stripe invoice. Stripe said: The payment method type \"{off}\" is invalid. Please ensure the provided type is activated in your dashboard.");
        var i = new FakeInvoice
        {
            Id = $"in_fake{s.Next++}",
            Number = $"FAKE-{s.Invoices.Count + 1:0000}",
            Customer = r.CustomerId,
            Lines = r.Lines.ToList(),
            Status = "open",
            Emailed = r.SendEmail,
            PaymentMethodTypes = r.PaymentMethodTypes?.ToList(),
            AutoAdvance = false,
        };
        s.Invoices.Add(i);
        s.Idempotency[key] = i.Id;
        return ToRecord(s, i);
    });

    public StripeInvoiceRecord Invoice(string id) => Change(s => { Log(s, "invoice"); return ToRecord(s, FindInvoice(s, id)); });

    public StripeInvoiceRecord SendInvoice(string id, string idempotencyKey) => Change(s =>
    {
        Log(s, "send-invoice");
        if (s.Idempotency.TryGetValue(idempotencyKey, out var done)) return ToRecord(s, FindInvoice(s, done));
        var i = FindInvoice(s, id);
        if (i.Status != "open") throw new StripeProblem($"Stripe could not send the Stripe invoice. Stripe said: invoice is {i.Status}.");
        i.Emailed = true;
        s.Idempotency[idempotencyKey] = i.Id;
        return ToRecord(s, i);
    });

    public IReadOnlyList<StripeLine> InvoiceLines(string invoiceId) => Change(s =>
    {
        Log(s, "invoice-lines");
        // As real Stripe reads them back: a flat item has a quantity of 1 at its total.
        return (IReadOnlyList<StripeLine>)FindInvoice(s, invoiceId).Lines
            .Select(l => l.Quantity is null ? l with { Quantity = 1m, UnitCents = l.AmountCents } : l)
            .ToList();
    });

    public StripeInvoiceRecord Void(string id) => Change(s =>
    {
        Log(s, "void");
        var i = FindInvoice(s, id);
        if (i.Status != "open") throw new StripeProblem($"Stripe could not void the Stripe invoice. Stripe said: invoice is {i.Status}.");
        i.Status = "void";
        return ToRecord(s, i);
    });

    public StripeInvoiceRecord MarkPaidOutOfBand(string id) => Change(s =>
    {
        Log(s, "paid-out-of-band");
        var i = FindInvoice(s, id);
        if (i.Status != "open") throw new StripeProblem($"Stripe could not mark the Stripe invoice paid. Stripe said: invoice is {i.Status}.");
        i.Payments.Add(new FakePayment { Id = $"inpay_fake{s.Next++}", Amount = i.Total - i.Paid, PaidAt = DateTime.UtcNow, PaymentIntent = null });
        i.Status = "paid";
        return ToRecord(s, i);
    });

    public IReadOnlyList<StripeInvoicePaymentRecord> PaidPayments(string invoiceId) => Change(s =>
    {
        Log(s, "payments");
        return (IReadOnlyList<StripeInvoicePaymentRecord>)FindInvoice(s, invoiceId).Payments
            .Select(p => new StripeInvoicePaymentRecord(p.Id, p.Amount, p.PaidAt, p.PaymentIntent)).ToList();
    });

    public long? Fee(string paymentIntentId) => Change(s =>
    {
        Log(s, "fee");
        return s.Invoices.SelectMany(i => i.Payments).Single(p => p.PaymentIntent == paymentIntentId).Fee;
    });

    // ------------------------------------------------------------------ helpers

    private static void Log(State s, string call)
    {
        if (s.Offline) throw new StripeProblem("Could not reach Stripe. Check the internet connection and try again. Nothing was changed in ProfitDjinn.");
        s.Calls.Add(call);
    }

    private static FakeCustomer FindCustomer(State s, string id) =>
        s.Customers.SingleOrDefault(c => c.Id == id) ?? throw new StripeProblem($"Stripe could not find customer {id}.", new KeyNotFoundException(id), notFound: true);

    private static FakeInvoice FindInvoice(State s, string id) =>
        s.Invoices.SingleOrDefault(i => i.Id == id) ?? throw new StripeProblem($"Stripe could not find invoice {id}.", new KeyNotFoundException(id), notFound: true);

    private static StripeCustomerRecord ToRecord(FakeCustomer c) => new(c.Id, c.Name, c.Email, c.Phone, c.Created, c.Tag);

    private static StripeInvoiceRecord ToRecord(State s, FakeInvoice i) =>
        new(i.Id, i.Number, i.Status == "open" ? $"https://invoice.stripe.com/i/fake/{i.Id}" : null, i.Status, s.Livemode, Math.Max(0, i.Total - i.Paid),
            i.LatestRevision, i.Total);

    private T Change<T>(Func<State, T> work)
    {
        lock (_lock)
        {
            var s = Load();
            try
            {
                return work(s);
            }
            finally
            {
                if (_path is not null) File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
    }

    private State Load() =>
        _path is not null && File.Exists(_path)
            ? JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? new State()
            : _path is not null ? new State() : _memory;
}
