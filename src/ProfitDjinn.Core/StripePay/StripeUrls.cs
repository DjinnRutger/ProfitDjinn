namespace ProfitDjinn.Core.StripePay;

/// <summary>
/// 2.15. Stripe Dashboard pages built from an object id. Test-mode pages live under /test. The hosted
/// payment page ("Open Invoice") is not built here: it is the URL Stripe returns, kept in the link's data.
/// </summary>
public static class StripeUrls
{
    private const string Dashboard = "https://dashboard.stripe.com/";

    public static string Customer(string stripeCustomerId, bool live) =>
        $"{Dashboard}{(live ? "" : "test/")}customers/{stripeCustomerId}";

    public static string Invoice(string stripeInvoiceId, bool live) =>
        $"{Dashboard}{(live ? "" : "test/")}invoices/{stripeInvoiceId}";
}
