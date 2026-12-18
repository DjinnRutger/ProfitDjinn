namespace ProfitDjinn.Core.StripePay;

/// <summary>A customer as Stripe holds it. <paramref name="TaggedLocalId"/> is the
/// <c>profitdjinn_customer_id</c> metadata ProfitDjinn sets when it links or creates one.</summary>
public sealed record StripeCustomerRecord(string Id, string Name, string Email, string Phone, DateTime Created, long? TaggedLocalId);

/// <summary>One invoice item, in cents. Negative for credit or payments already received.
/// With <paramref name="Quantity"/> and <paramref name="UnitCents"/> (always both or neither)
/// Stripe shows "1.5 x $40.00" in its own columns; without them, one item of the total.
/// <paramref name="ServiceStart"/> and <paramref name="ServiceEnd"/> (both or neither, the same day
/// for a single date) become the item's service period.</summary>
public sealed record StripeLine(string Description, long AmountCents, decimal? Quantity = null, decimal? UnitCents = null,
    DateOnly? ServiceStart = null, DateOnly? ServiceEnd = null);

/// <summary>Everything needed to create, finalize and (optionally) email one Stripe invoice.</summary>
/// <param name="IdempotencyBase">Unique per local invoice and send attempt; every create call
/// derives its Stripe idempotency key from it, so a retry after a crash cannot make a second invoice.</param>
/// <param name="PaymentMethodTypes">2.15: limits the payment page (["us_bank_account"] for ACH, ["card"]
/// for Card); null leaves Stripe's own choice (<see cref="Rules.StripeMethods"/>).</param>
public sealed record StripeInvoiceRequest(string CustomerId, IReadOnlyList<StripeLine> Lines, int DaysUntilDue,
    string LocalNumber, long LocalId, bool SendEmail, string IdempotencyBase, IReadOnlyList<string>? PaymentMethodTypes = null);

/// <summary>A Stripe invoice. Status is Stripe's: draft, open, paid, void, uncollectible.
/// 2.12: <paramref name="LatestRevision"/> is the invoice that replaced this one when it was edited
/// in the Stripe Dashboard (Stripe voids the original); <paramref name="TotalCents"/> is its total,
/// after any tax or discount Stripe added.</summary>
public sealed record StripeInvoiceRecord(string Id, string? Number, string? HostedUrl, string Status, bool Livemode, long AmountRemainingCents,
    string? LatestRevision = null, long TotalCents = 0);

/// <summary>A paid invoice payment (Stripe's invoice_payment object).</summary>
public sealed record StripeInvoicePaymentRecord(string Id, long AmountPaidCents, DateTime? PaidAtUtc, string? PaymentIntentId);

/// <summary>What Test Connection reports.</summary>
public sealed record StripeCheck(bool Livemode, int CustomerCount);

/// <summary>
/// Everything ProfitDjinn asks of Stripe, and nothing more. <see cref="StripeGateway"/> is the
/// real one; <see cref="FakeStripeGateway"/> stands in for tests and smoke runs. Calls are
/// synchronous and slow (network): never call them inside a database transaction or on the UI
/// thread. Failures throw <see cref="StripeProblem"/> with a message a user can act on.
/// </summary>
public interface IStripeGateway
{
    StripeCheck Check();

    /// <summary>Every customer in the account (paged through). A one-person shop has hundreds at most.</summary>
    IReadOnlyList<StripeCustomerRecord> Customers();

    StripeCustomerRecord Customer(string id);

    StripeCustomerRecord CreateCustomer(string name, string email, string phone, long localId, string idempotencyKey);

    /// <summary>Sets <c>metadata.profitdjinn_customer_id</c>. The only change ProfitDjinn makes to an existing customer.</summary>
    void TagCustomer(string id, long localId);

    /// <summary>Creates the invoice with its items, finalizes it, and emails it when asked.</summary>
    StripeInvoiceRecord CreateInvoice(StripeInvoiceRequest request);

    StripeInvoiceRecord Invoice(string id);

    /// <summary>2.15. Emails an open invoice that was created without being sent ("Create in Stripe").</summary>
    StripeInvoiceRecord SendInvoice(string id, string idempotencyKey);

    /// <summary>2.12. The invoice's line items as Stripe has them now, in order.</summary>
    IReadOnlyList<StripeLine> InvoiceLines(string invoiceId);

    StripeInvoiceRecord Void(string id);

    /// <summary>Marks an open invoice paid outside Stripe, so Stripe stops reminding the customer.</summary>
    StripeInvoiceRecord MarkPaidOutOfBand(string id);

    IReadOnlyList<StripeInvoicePaymentRecord> PaidPayments(string invoiceId);

    /// <summary>Stripe's fee on the payment, in cents; null while Stripe has not settled it yet.</summary>
    long? Fee(string paymentIntentId);
}

/// <summary>A Stripe call failed. The message says what happened and what to do; nothing in
/// ProfitDjinn was changed by the failed call.</summary>
public sealed class StripeProblem : UserFacingException
{
    /// <summary>True when Stripe says the object does not exist (wrong account or test/live mode).</summary>
    public bool NotFound { get; }

    public StripeProblem(string message) : base(message) { }

    public StripeProblem(string message, Exception inner, bool notFound = false) : base(message, inner)
    {
        NotFound = notFound;
    }
}
