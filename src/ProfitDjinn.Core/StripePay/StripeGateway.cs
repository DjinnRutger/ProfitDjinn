using System.Globalization;
using System.Net;
using SN = global::Stripe;

namespace ProfitDjinn.Core.StripePay;

/// <summary>
/// The real Stripe, through the official Stripe.net library (the API version is the one that
/// library release is pinned to). Each method is one small, readable sequence of calls; every
/// Stripe error becomes a <see cref="StripeProblem"/> whose message says what to do.
/// </summary>
public sealed class StripeGateway : IStripeGateway
{
    public const string LocalIdKey = "profitdjinn_customer_id";

    private readonly SN.StripeClient _client;

    public StripeGateway(string apiKey) => _client = new SN.StripeClient(apiKey);

    public StripeCheck Check() => Call("check the key", () =>
    {
        var page = _client.V1.Customers.List(new SN.CustomerListOptions { Limit = 1 });
        bool live = page.Data.FirstOrDefault()?.Livemode ?? false;
        return new StripeCheck(live, page.Data.Count);
    });

    public IReadOnlyList<StripeCustomerRecord> Customers() => Call("read your Stripe customers", () =>
        _client.V1.Customers.ListAutoPaging(new SN.CustomerListOptions { Limit = 100 })
            .Where(c => c.Deleted != true)
            .Select(ToRecord)
            .ToList());

    public StripeCustomerRecord Customer(string id) => Call("read the Stripe customer", () => ToRecord(_client.V1.Customers.Get(id)));

    public StripeCustomerRecord CreateCustomer(string name, string email, string phone, long localId, string idempotencyKey) =>
        Call("create the Stripe customer", () => ToRecord(_client.V1.Customers.Create(new SN.CustomerCreateOptions
        {
            Name = name,
            Email = Blank(email),
            Phone = Blank(phone),
            Metadata = new Dictionary<string, string> { [LocalIdKey] = localId.ToString(CultureInfo.InvariantCulture) },
        }, new SN.RequestOptions { IdempotencyKey = idempotencyKey })));

    public void TagCustomer(string id, long localId) => Call("label the Stripe customer", () =>
        _client.V1.Customers.Update(id, new SN.CustomerUpdateOptions
        {
            Metadata = new Dictionary<string, string> { [LocalIdKey] = localId.ToString(CultureInfo.InvariantCulture) },
        }));

    public StripeInvoiceRecord CreateInvoice(StripeInvoiceRequest r) => Call("create the Stripe invoice", () =>
    {
        var meta = new Dictionary<string, string>
        {
            ["profitdjinn_invoice_id"] = r.LocalId.ToString(CultureInfo.InvariantCulture),
            ["profitdjinn_invoice_number"] = r.LocalNumber,
        };
        // auto_advance off: ProfitDjinn finalizes and sends itself, right now, exactly once.
        var invoice = _client.V1.Invoices.Create(new SN.InvoiceCreateOptions
        {
            Customer = r.CustomerId,
            CollectionMethod = "send_invoice",
            DaysUntilDue = r.DaysUntilDue,
            AutoAdvance = false,
            PendingInvoiceItemsBehavior = "exclude",
            Description = $"Invoice {r.LocalNumber}",
            Metadata = meta,
            // 2.15: ACH only or Card only; null leaves the account's own payment methods.
            PaymentSettings = r.PaymentMethodTypes is { Count: > 0 } types
                ? new SN.InvoicePaymentSettingsOptions { PaymentMethodTypes = types.ToList() }
                : null,
        }, Key(r, "create"));

        int n = 0;
        long difference = 0;
        foreach (var line in r.Lines)
        {
            n++;
            var item = _client.V1.InvoiceItems.Create(new SN.InvoiceItemCreateOptions
            {
                Customer = r.CustomerId,
                Invoice = invoice.Id,
                // Stripe takes either the total or quantity and unit price, not both.
                Amount = line.Quantity is null ? line.AmountCents : null,
                QuantityDecimal = line.Quantity,
                UnitAmountDecimal = line.UnitCents,
                Period = Period(line),
                Currency = "usd",
                Description = line.Description,
            }, Key(r, $"item-{n}"));
            difference += line.AmountCents - item.Amount;
        }
        // Stripe multiplied quantity by price itself; if it rounded a part-cent the other way, make
        // it up, so the customer is asked for exactly the balance due.
        if (difference != 0)
            _client.V1.InvoiceItems.Create(new SN.InvoiceItemCreateOptions
            {
                Customer = r.CustomerId,
                Invoice = invoice.Id,
                Amount = difference,
                Currency = "usd",
                Description = "Rounding",
            }, Key(r, "item-rounding"));

        if (invoice.Status == "draft")
            invoice = _client.V1.Invoices.FinalizeInvoice(invoice.Id, new SN.InvoiceFinalizeOptions { AutoAdvance = false }, Key(r, "finalize"));
        if (r.SendEmail && invoice.Status == "open")
            invoice = _client.V1.Invoices.SendInvoice(invoice.Id, null, Key(r, "send"));
        return ToRecord(invoice);
    });

    public StripeInvoiceRecord Invoice(string id) => Call("read the Stripe invoice", () => ToRecord(_client.V1.Invoices.Get(id)));

    public StripeInvoiceRecord SendInvoice(string id, string idempotencyKey) => Call("send the Stripe invoice", () =>
        ToRecord(_client.V1.Invoices.SendInvoice(id, null, new SN.RequestOptions { IdempotencyKey = idempotencyKey })));

    // Stripe lists an invoice's lines newest first (seen in test mode, 2026-12-18, on a sent invoice and
    // on a Dashboard revision); ProfitDjinn reads them in the order they were added, as on the invoice.
    public IReadOnlyList<StripeLine> InvoiceLines(string invoiceId) => Call("read the Stripe invoice's lines", () =>
        _client.V1.Invoices.LineItems.ListAutoPaging(invoiceId, new SN.InvoiceLineItemListOptions { Limit = 100 })
            .Select(ToLine)
            .Reverse()
            .ToList());

    public StripeInvoiceRecord Void(string id) => Call("void the Stripe invoice", () => ToRecord(_client.V1.Invoices.VoidInvoice(id)));

    public StripeInvoiceRecord MarkPaidOutOfBand(string id) => Call("mark the Stripe invoice paid", () =>
        ToRecord(_client.V1.Invoices.Pay(id, new SN.InvoicePayOptions { PaidOutOfBand = true })));

    public IReadOnlyList<StripeInvoicePaymentRecord> PaidPayments(string invoiceId) => Call("read the invoice's Stripe payments", () =>
        _client.V1.InvoicePayments.ListAutoPaging(new SN.InvoicePaymentListOptions { Invoice = invoiceId, Status = "paid" })
            .Select(p => new StripeInvoicePaymentRecord(p.Id, p.AmountPaid ?? 0, p.StatusTransitions?.PaidAt, p.Payment?.PaymentIntentId))
            .ToList());

    public long? Fee(string paymentIntentId) => Call("read Stripe's fee", () =>
    {
        var intent = _client.V1.PaymentIntents.Get(paymentIntentId, new SN.PaymentIntentGetOptions
        {
            Expand = new List<string> { "latest_charge.balance_transaction" },
        });
        return intent.LatestCharge?.BalanceTransaction?.Fee;
    });

    // ------------------------------------------------------------------ helpers

    private static SN.RequestOptions Key(StripeInvoiceRequest r, string step) => new() { IdempotencyKey = $"{r.IdempotencyBase}-{step}" };

    /// <summary>
    /// The service dates as Stripe times. Midday UTC is the same calendar day in every US time zone,
    /// whatever the account is set to. The end is an hour later than the start's time because Stripe
    /// prints a period only when start and end differ, and a single service date must still show.
    /// </summary>
    private static SN.InvoiceItemPeriodOptions? Period(StripeLine line) =>
        line.ServiceStart is { } start && line.ServiceEnd is { } end
            ? new SN.InvoiceItemPeriodOptions
            {
                Start = start.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc),
                End = end.ToDateTime(new TimeOnly(13, 0), DateTimeKind.Utc),
            }
            : null;

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static StripeCustomerRecord ToRecord(SN.Customer c) => new(
        c.Id, c.Name ?? "", c.Email ?? "", c.Phone ?? "", c.Created,
        c.Metadata is not null && c.Metadata.TryGetValue(LocalIdKey, out var v) && long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null);

    private static StripeInvoiceRecord ToRecord(SN.Invoice i) =>
        new(i.Id, i.Number, i.HostedInvoiceUrl, i.Status ?? "", i.Livemode, i.AmountRemaining, i.LatestRevisionId, i.Total);

    /// <summary>
    /// 2.12. A Stripe line as ProfitDjinn sends one. Stripe gives every item a period; one whose
    /// start and end are the same moment is Stripe's default, not service dates. ProfitDjinn sends a
    /// single date as 12:00 to 13:00 UTC (<see cref="Period"/>), which reads back as that one day.
    /// </summary>
    private static StripeLine ToLine(SN.InvoiceLineItem li)
    {
        decimal? quantity = li.QuantityDecimal ?? li.Quantity;
        decimal? unit = li.Pricing?.UnitAmountDecimal;
        var line = quantity is not null && unit is not null
            ? new StripeLine(li.Description ?? "", li.Amount, quantity, unit)
            : new StripeLine(li.Description ?? "", li.Amount);
        if (li.Period is { } p && p.End > p.Start)
            line = line with { ServiceStart = UtcDay(p.Start), ServiceEnd = UtcDay(p.End) };
        return line;
    }

    // Stripe.net reads Unix times as UTC; a Local value is converted, anything else taken as UTC.
    private static DateOnly UtcDay(DateTime t) => DateOnly.FromDateTime(t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : t);

    private static void Call(string what, Action work) => Call<object?>(what, () => { work(); return null; });

    /// <summary>Runs one Stripe exchange and turns any failure into words the user can act on.</summary>
    private static T Call<T>(string what, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (SN.StripeException e)
        {
            string detail = e.StripeError?.Message ?? e.Message;
            if (e.StripeError?.Type == "api_connection_error" || e.InnerException is HttpRequestException or TaskCanceledException)
                throw new StripeProblem($"Could not reach Stripe to {what}. Check the internet connection and try again. Nothing was changed in ProfitDjinn.", e);
            throw e.HttpStatusCode switch
            {
                HttpStatusCode.Unauthorized => new StripeProblem($"Stripe refused the key while trying to {what}. It may have been rolled or deleted: paste a current key in Settings > Payments.", e),
                HttpStatusCode.Forbidden => new StripeProblem($"The Stripe key is not allowed to {what}. If it is a restricted key, give it the permissions listed in Settings > Payments. Stripe said: {detail}", e),
                HttpStatusCode.NotFound => new StripeProblem($"Stripe could not find what ProfitDjinn asked for while trying to {what}. The key may be for a different Stripe account, or test mode instead of live mode. Stripe said: {detail}", e, notFound: true),
                HttpStatusCode.TooManyRequests => new StripeProblem($"Stripe asked ProfitDjinn to slow down while trying to {what}. Wait a minute and try again.", e),
                _ => new StripeProblem($"Stripe could not {what}. Stripe said: {detail}", e),
            };
        }
        catch (HttpRequestException e)
        {
            throw new StripeProblem($"Could not reach Stripe to {what}. Check the internet connection and try again. Nothing was changed in ProfitDjinn.", e);
        }
        catch (TaskCanceledException e)
        {
            throw new StripeProblem($"Stripe did not answer in time while trying to {what}. Try again in a minute.", e);
        }
    }
}
