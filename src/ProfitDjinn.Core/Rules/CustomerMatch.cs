using System.Text;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Core.Rules;

public enum MatchStrength { Possible, Likely, Strong }

/// <summary>A Stripe customer that may be the same person as a ProfitDjinn customer, and why.</summary>
/// <param name="LinkedToLocalId">Set when another ProfitDjinn customer is already linked to it: it cannot be linked twice.</param>
public sealed record MatchCandidate(StripeCustomerRecord Customer, int Score, MatchStrength Strength,
    IReadOnlyList<string> Reasons, long? LinkedToLocalId = null);

/// <summary>
/// 2.10. Finds the Stripe customers a ProfitDjinn customer may already be, so the user links the
/// right one instead of creating a duplicate over a typo ("Smith Plumbng"), a suffix ("Smith
/// Plumbing LLC") or "&amp;" against "and". Stripe's own search matches exact values only, so the
/// matching is done here, on the full customer list. It only suggests: the user always confirms.
/// </summary>
public static class CustomerMatch
{
    public const int StrongScore = 60;
    public const int LikelyScore = 35;
    public const int PossibleScore = 15;

    /// <summary>Words that say what kind of business it is, not which one.</summary>
    private static readonly HashSet<string> Suffixes = new(StringComparer.Ordinal)
    {
        "llc", "l", "lc", "inc", "incorporated", "co", "company", "corp", "corporation", "ltd", "limited",
        "pllc", "plc", "lp", "llp", "pc", "the",
    };

    /// <summary>Shared mail domains say nothing about who someone is.</summary>
    private static readonly HashSet<string> FreeMail = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "yahoo.com", "hotmail.com", "outlook.com", "live.com", "msn.com", "aol.com",
        "icloud.com", "me.com", "comcast.net", "att.net", "sbcglobal.net", "protonmail.com", "proton.me",
    };

    /// <summary>The best candidates, strongest first. Anything scoring under "possible" is left out.</summary>
    public static IReadOnlyList<MatchCandidate> Rank(string name, string? email, string? phone,
        IEnumerable<StripeCustomerRecord> stripe, int take = 5) =>
        stripe.Select(s => Score(name, email, phone, s))
              .Where(c => c is not null)
              .Select(c => c!)
              .OrderByDescending(c => c.Score)
              .ThenBy(c => c.Customer.Name, StringComparer.OrdinalIgnoreCase)
              .Take(take)
              .ToList();

    /// <summary>One comparison; null when nothing about the two is alike.</summary>
    public static MatchCandidate? Score(string name, string? email, string? phone, StripeCustomerRecord s)
    {
        int score = 0;
        var reasons = new List<string>();

        string e1 = (email ?? "").Trim(), e2 = (s.Email ?? "").Trim();
        if (e1.Length > 0 && e2.Length > 0)
        {
            if (string.Equals(e1, e2, StringComparison.OrdinalIgnoreCase))
            {
                score += 60;
                reasons.Add("Same email");
            }
            else if (Domain(e1) is { } d1 && Domain(e2) is { } d2 && string.Equals(d1, d2, StringComparison.OrdinalIgnoreCase) && !FreeMail.Contains(d1))
            {
                score += 15; // someone at the same business: worth showing, never enough alone to call it a match
                reasons.Add($"Same email domain ({d1})");
            }
        }

        string p1 = Digits(phone), p2 = Digits(s.Phone);
        if (p1.Length >= 7 && p1 == p2)
        {
            score += 40;
            reasons.Add("Same phone");
        }

        string n1 = NormalizeName(name), n2 = NormalizeName(s.Name);
        if (n1.Length > 0 && n2.Length > 0)
        {
            if (n1 == n2)
            {
                score += 50;
                reasons.Add(string.Equals(name.Trim(), s.Name.Trim(), StringComparison.OrdinalIgnoreCase) ? "Same name" : "Same name, written differently");
            }
            else if (Similarity(n1, n2) >= 0.85)
            {
                score += 35;
                reasons.Add("Name nearly the same (a typo?)");
            }
            else if (Math.Min(n1.Length, n2.Length) >= 4 && (n1.Contains(n2, StringComparison.Ordinal) || n2.Contains(n1, StringComparison.Ordinal)))
            {
                score += 25;
                reasons.Add("One name contains the other");
            }
            else if (SharedWords(n1, n2) >= 0.5)
            {
                score += 15;
                reasons.Add("Names share words");
            }
        }

        if (score < PossibleScore) return null;
        var strength = score >= StrongScore ? MatchStrength.Strong : score >= LikelyScore ? MatchStrength.Likely : MatchStrength.Possible;
        return new MatchCandidate(s, score, strength, reasons);
    }

    /// <summary>Lower case, "&amp;" as "and", no punctuation, no LLC/Inc/Co/The, single spaces.</summary>
    public static string NormalizeName(string? name)
    {
        var sb = new StringBuilder();
        foreach (char ch in (name ?? "").ToLowerInvariant().Replace("&", " and ").Replace("+", " and "))
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Suffixes.Contains(w)).ToList();
        return string.Join(' ', words);
    }

    /// <summary>The last ten digits of a phone number, so "+1 (402) 555-0100" equals "402.555.0100".</summary>
    public static string Digits(string? phone)
    {
        string d = new((phone ?? "").Where(char.IsDigit).ToArray());
        return d.Length > 10 ? d[^10..] : d;
    }

    /// <summary>1 for equal strings, falling with each letter added, dropped or changed.</summary>
    public static double Similarity(string a, string b)
    {
        int longest = Math.Max(a.Length, b.Length);
        return longest == 0 ? 1.0 : 1.0 - (double)Distance(a, b) / longest;
    }

    /// <summary>Levenshtein distance: the fewest single-letter edits from one to the other.</summary>
    public static int Distance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    private static double SharedWords(string a, string b)
    {
        var wa = a.Split(' ').ToHashSet();
        var wb = b.Split(' ').ToHashSet();
        int union = wa.Union(wb).Count();
        return union == 0 ? 0 : (double)wa.Intersect(wb).Count() / union;
    }

    private static string? Domain(string email)
    {
        int at = email.LastIndexOf('@');
        return at > 0 && at < email.Length - 1 ? email[(at + 1)..] : null;
    }
}
