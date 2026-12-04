using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Tests;

/// <summary>2.10: finding the Stripe customer someone already is, so a typo does not make a duplicate.</summary>
public class CustomerMatchTests
{
    private static StripeCustomerRecord S(string name, string email = "", string phone = "") =>
        new("cus_" + name.GetHashCode().ToString("x"), name, email, phone, new DateTime(2026, 1, 1), null);

    private static MatchCandidate? Score(string name, StripeCustomerRecord s, string email = "", string phone = "") =>
        CustomerMatch.Score(name, email, phone, s);

    [Theory]
    [InlineData("Smith Plumbing", "Smith Plumbng")]          // one letter dropped
    [InlineData("Smith Plumbing", "Smtih Plumbing")]         // two letters swapped
    [InlineData("Johnson Electric", "Jonson Electric")]
    public void A_typo_is_still_a_likely_match(string ours, string theirs)
    {
        var m = Score(ours, S(theirs));
        Assert.NotNull(m);
        Assert.Equal(MatchStrength.Likely, m!.Strength);
        Assert.Contains("typo", m.Reasons.Single());
    }

    [Theory]
    [InlineData("Smith Plumbing", "Smith Plumbing, LLC")]
    [InlineData("Smith Plumbing Inc.", "SMITH PLUMBING")]
    [InlineData("Smith & Sons", "Smith and Sons")]
    [InlineData("The Glass Shop", "Glass Shop Co")]
    public void Suffixes_case_punctuation_and_ampersands_are_ignored(string ours, string theirs)
    {
        Assert.Equal(CustomerMatch.NormalizeName(ours), CustomerMatch.NormalizeName(theirs));
        Assert.Equal(MatchStrength.Likely, Score(ours, S(theirs))!.Strength);
    }

    [Fact]
    public void Same_email_is_strong_even_with_a_different_name()
    {
        var m = Score("Bob's Place", S("Robert Jones", "Bob@Example.com"), email: "bob@example.com")!;
        Assert.Equal(MatchStrength.Strong, m.Strength);
        Assert.Contains("Same email", m.Reasons);
    }

    [Fact]
    public void Same_phone_in_any_format_counts()
    {
        var m = Score("Maple Street HOA", S("Maple St Homeowners", phone: "+1 (402) 555-0142"), phone: "402.555.0142")!;
        Assert.Contains("Same phone", m.Reasons);
        Assert.True(m.Score >= CustomerMatch.LikelyScore);
    }

    [Fact]
    public void Same_name_with_a_different_email_is_still_flagged()
    {
        var m = Score("Smith Plumbing", S("Smith Plumbing", "billing@smith.example"), email: "office@other.example")!;
        Assert.Equal(MatchStrength.Likely, m.Strength);
        Assert.Contains("Same name", m.Reasons);
    }

    [Fact]
    public void A_shared_free_mail_domain_says_nothing()
    {
        Assert.Null(Score("Alice Cooper", S("Zed Baker", "zed@gmail.com"), email: "alice@gmail.com"));
        var work = Score("Alice Cooper", S("Zed Baker", "zed@acme.example"), email: "alice@acme.example");
        Assert.Contains("Same email domain (acme.example)", work!.Reasons);
        Assert.Equal(MatchStrength.Possible, work.Strength);
    }

    [Fact]
    public void Unrelated_customers_are_left_out_and_the_best_comes_first()
    {
        var list = new[] { S("Zed's Bakery"), S("Smith Plumbing LLC", "office@smith.example"), S("Smith Plumbng"), S("Acme Roofing") };
        var ranked = CustomerMatch.Rank("Smith Plumbing", "office@smith.example", "", list);
        Assert.Equal(new[] { "Smith Plumbing LLC", "Smith Plumbng" }, ranked.Select(r => r.Customer.Name));
        Assert.Equal(MatchStrength.Strong, ranked[0].Strength);
    }

    [Fact]
    public void Distance_counts_single_letter_edits()
    {
        Assert.Equal(0, CustomerMatch.Distance("abc", "abc"));
        Assert.Equal(1, CustomerMatch.Distance("plumbing", "plumbng"));
        Assert.Equal(3, CustomerMatch.Distance("kitten", "sitting"));
    }
}
