namespace ProfitDjinn.Core.Rules;

/// <summary>
/// 2.15 (review round 2, request 4). How an invoice's payment method limits what Stripe's payment
/// page offers: ACH allows only a US bank account, Card only a card; any other method leaves
/// Stripe's own choice (whatever the account has turned on). Keyed on the payment type's code, so a
/// renamed "Card" still means card.
/// </summary>
public static class StripeMethods
{
    public const string Card = "card";
    public const string UsBankAccount = "us_bank_account";

    /// <summary>The payment_method_types for an invoice with this method; null for Stripe's default.</summary>
    public static IReadOnlyList<string>? For(string? code) => code switch
    {
        "ach" => new[] { UsBankAccount },
        "credit_card" => new[] { Card },
        _ => null,
    };

    /// <summary>"ACH only", "Card only", or null when Stripe chooses.</summary>
    public static string? Describe(IReadOnlyList<string>? types) => types switch
    {
        [UsBankAccount] => "ACH only",
        [Card] => "Card only",
        _ => null,
    };

    /// <summary>Whether two methods limit Stripe the same way (both null, or the same list).</summary>
    public static bool Same(string? a, string? b) => SameTypes(For(a), For(b));

    /// <summary>Whether two payment_method_types lists are the same (both null, or equal).</summary>
    public static bool SameTypes(IReadOnlyList<string>? x, IReadOnlyList<string>? y) =>
        (x, y) switch
        {
            (null, null) => true,
            ({ } a, { } b) => a.SequenceEqual(b),
            _ => false,
        };
}
