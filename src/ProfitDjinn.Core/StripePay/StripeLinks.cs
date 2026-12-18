using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Data.Sqlite;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Services;

namespace ProfitDjinn.Core.StripePay;

/// <summary>A row of external_links.</summary>
public sealed class LinkRow
{
    public long Id { get; set; }
    public string Provider { get; set; } = "";
    public string Entity { get; set; } = "";
    public long? LocalId { get; set; }
    public string ExternalId { get; set; } = "";
    public string? Data { get; set; }
    public string? SyncedAt { get; set; }
    public string? CreatedAt { get; set; }
}

/// <summary>What a customer link remembers about the Stripe customer, shown before every send.</summary>
public sealed record CustomerLinkData(string Name, string Email, string Phone, bool Livemode, bool CreatedByProfitDjinn);

/// <summary>What an invoice link remembers. Status is Stripe's; <see cref="Settled"/> means sync is done with it.
/// 2.12: <see cref="ChangedHere"/>: the invoice's lines were changed in ProfitDjinn after it was sent,
/// so Stripe still asks for the old ones. <see cref="RevisionChecked"/>: a void copy whose possible
/// Dashboard revision has been looked for (once).</summary>
public sealed record InvoiceLinkData(string? Number, string? Url, string Status, bool Livemode, bool Emailed,
    long AmountCents, long LocalInvoiceId, bool PaidOutOfBand = false, bool Settled = false,
    bool ChangedHere = false, bool RevisionChecked = false,
    // 2.15: payment_method_types it was created with (ACH only, Card only); null for Stripe's choice.
    IReadOnlyList<string>? MethodTypes = null);

/// <summary>What a payment link remembers: the amount, and Stripe's fee once it is known and recorded.</summary>
public sealed record PaymentLinkData(string InvoiceExternalId, long LocalInvoiceId, string? PaymentIntentId, long AmountCents,
    string PaidOn, long? FeeCents = null, long? FeeExpenseId = null);

/// <summary>A customer's link to Stripe, for screens.</summary>
public sealed record StripeCustomerLink(string StripeId, CustomerLinkData Data);

/// <summary>An invoice's link to Stripe, for screens. Open means the customer can pay it in Stripe now.</summary>
public sealed record StripeInvoiceLink(string StripeId, InvoiceLinkData Data)
{
    public bool IsOpen => Data.Status == "open";
}

/// <summary>
/// Reads and writes external_links for Stripe, and the clean-up every delete path must call
/// (foreign keys are off, as everywhere in this schema). Takes the caller's transaction.
/// </summary>
internal static class StripeLinks
{
    public const string Provider = "stripe";
    public const string Customer = "customer";
    public const string Invoice = "invoice";
    public const string Payment = "payment";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string ToJson<T>(T data) => JsonSerializer.Serialize(data, Json);

    public static T FromJson<T>(LinkRow row) =>
        JsonSerializer.Deserialize<T>(row.Data ?? "{}", Json) ?? throw new InvalidOperationException($"external_links row {row.Id} has no data.");

    public static LinkRow? ByLocal(SqliteConnection db, SqliteTransaction? tx, string entity, long localId) =>
        db.QuerySingleOrDefault<LinkRow>("SELECT * FROM external_links WHERE provider = @Provider AND entity = @entity AND local_id = @localId",
            new { Provider, entity, localId }, tx);

    public static LinkRow? ByExternal(SqliteConnection db, SqliteTransaction? tx, string externalId) =>
        db.QuerySingleOrDefault<LinkRow>("SELECT * FROM external_links WHERE provider = @Provider AND external_id = @externalId",
            new { Provider, externalId }, tx);

    public static List<LinkRow> All(SqliteConnection db, SqliteTransaction? tx, string entity) =>
        db.Query<LinkRow>("SELECT * FROM external_links WHERE provider = @Provider AND entity = @entity ORDER BY id", new { Provider, entity }, tx).ToList();

    public static void Insert<T>(SqliteConnection db, SqliteTransaction tx, string entity, long? localId, string externalId, T data) =>
        db.Execute("""
            INSERT INTO external_links (provider, entity, local_id, external_id, data, synced_at, created_at)
            VALUES (@Provider, @entity, @localId, @externalId, @data, @now, @now)
            """, new { Provider, entity, localId, externalId, data = ToJson(data), now = SqlFormat.NowUtc() }, tx);

    public static void Save<T>(SqliteConnection db, SqliteTransaction tx, long rowId, T data) =>
        db.Execute("UPDATE external_links SET data = @data, synced_at = @now WHERE id = @rowId",
            new { data = ToJson(data), now = SqlFormat.NowUtc(), rowId }, tx);

    /// <summary>The invoice's current Stripe invoice, if it has one.</summary>
    public static StripeInvoiceLink? InvoiceLink(SqliteConnection db, SqliteTransaction? tx, long invoiceId) =>
        ByLocal(db, tx, Invoice, invoiceId) is { } row ? new StripeInvoiceLink(row.ExternalId, FromJson<InvoiceLinkData>(row)) : null;

    public static StripeCustomerLink? CustomerLink(SqliteConnection db, SqliteTransaction? tx, long customerId) =>
        ByLocal(db, tx, Customer, customerId) is { } row ? new StripeCustomerLink(row.ExternalId, FromJson<CustomerLinkData>(row)) : null;

    // ------------------------------------------------------------------ guards for the invoice screens

    /// <summary>Refuses a change that would make Stripe ask for the wrong amount.</summary>
    public static void RequireNotOpen(SqliteConnection db, SqliteTransaction tx, long invoiceId, string invoiceNumber, string doing)
    {
        if (InvoiceLink(db, tx, invoiceId) is { IsOpen: true })
            throw new UserFacingException(
                $"Invoice {invoiceNumber} was sent with Stripe and is waiting to be paid there, so it can't {doing} " +
                "without Stripe asking for the wrong amount. Void it in Stripe first (Void in Stripe, on the invoice), then try again; " +
                "you can send it again afterwards.");
    }

    /// <summary>
    /// 2.12. The invoice's lines were changed while it is open in Stripe: Stripe still asks for the
    /// old ones until a Sync with Stripe sends the new version. True when there was an open copy.
    /// </summary>
    public static bool MarkChangedHere(SqliteConnection db, SqliteTransaction tx, long invoiceId)
    {
        if (InvoiceLink(db, tx, invoiceId) is not { IsOpen: true } link) return false;
        var row = ByLocal(db, tx, Invoice, invoiceId)!;
        Save(db, tx, row.Id, link.Data with { ChangedHere = true });
        return true;
    }

    // ------------------------------------------------------------------ clean-up (call before the rows go)

    /// <summary>Invoices about to be deleted: their links go (ids are reused after a delete), and the
    /// links of their payments lose the local id but stay, so a sync never imports those payments again.</summary>
    public static void ForgetInvoices(SqliteConnection db, SqliteTransaction tx, string invoiceWhere, object args)
    {
        db.Execute($"UPDATE external_links SET local_id = NULL WHERE provider = 'stripe' AND entity = 'payment' AND local_id IN (SELECT id FROM payments WHERE invoice_id IN (SELECT id FROM invoices WHERE {invoiceWhere}))", args, tx);
        db.Execute($"UPDATE external_links SET local_id = NULL WHERE provider = 'stripe' AND entity = 'invoice' AND local_id IN (SELECT id FROM invoices WHERE {invoiceWhere})", args, tx);
    }

    /// <summary>Payments about to be deleted. <paramref name="paymentWhere"/> is on payments. Returns how many came from Stripe.</summary>
    public static int ForgetPayments(SqliteConnection db, SqliteTransaction tx, string paymentWhere, object args) =>
        db.Execute($"UPDATE external_links SET local_id = NULL WHERE provider = 'stripe' AND entity = 'payment' AND local_id IN (SELECT id FROM payments WHERE {paymentWhere})", args, tx);

    public static void ForgetCustomer(SqliteConnection db, SqliteTransaction tx, long customerId) =>
        db.Execute("DELETE FROM external_links WHERE provider = 'stripe' AND entity = 'customer' AND local_id = @customerId", new { customerId }, tx);

    /// <summary>Invoices of this customer that are open in Stripe.</summary>
    public static List<string> OpenInvoiceNumbers(SqliteConnection db, SqliteTransaction? tx, long customerId) =>
        db.Query<(string Number, string Data)>("""
            SELECT i.invoice_number, l.data FROM external_links l JOIN invoices i ON i.id = l.local_id
            WHERE l.provider = 'stripe' AND l.entity = 'invoice' AND i.customer_id = @customerId
            ORDER BY i.invoice_number
            """, new { customerId }, tx)
          .Where(r => JsonSerializer.Deserialize<InvoiceLinkData>(r.Data, Json)?.Status == "open")
          .Select(r => r.Number)
          .ToList();

    /// <summary>A recurring schedule's invoices go out through Stripe as they are issued.</summary>
    public static bool AutoSend(SqliteConnection db, SqliteTransaction? tx, long recurringId) =>
        db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM stripe_auto_send WHERE recurring_id = @recurringId)", new { recurringId }, tx);

    public static void ForgetSchedules(SqliteConnection db, SqliteTransaction tx, string scheduleWhere, object args) =>
        db.Execute($"DELETE FROM stripe_auto_send WHERE recurring_id IN (SELECT id FROM recurring_invoices WHERE {scheduleWhere})", args, tx);
}
