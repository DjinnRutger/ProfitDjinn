using System.Security.Cryptography;
using System.Text;

namespace ProfitDjinn.Core.StripePay;

/// <summary>
/// The Stripe secret key, encrypted with Windows DPAPI for the current Windows user and kept in
/// <see cref="AppPaths.StripeKeyPath"/>: never in the database, so never in a backup, and useless
/// if the file is copied to another account or computer (the key must then be pasted again).
/// </summary>
// DPAPI is Windows-only, like the app itself (WPF). Core is built for net8.0 so its tests run
// anywhere; this class is the one Windows-only piece.
#pragma warning disable CA1416
public sealed class StripeKeyStore
{
    // Extra entropy: another program running as the same user cannot decrypt the file by
    // calling DPAPI without also knowing this value. Not a secret, just not the default.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ProfitDjinn.StripeKey.v1");

    private readonly string _path;

    public StripeKeyStore(string path) => _path = path;

    public bool HasKey => Load() is not null;

    /// <summary>Checks the shape of a pasted key and saves it. Throws a plain-words refusal for anything else.</summary>
    public void Save(string pasted)
    {
        string key = (pasted ?? "").Trim();
        if (key.StartsWith("pk_", StringComparison.Ordinal))
            throw new UserFacingException("That is a publishable key (pk_...). ProfitDjinn needs a secret or restricted key: rk_... (recommended) or sk_....");
        if (Mode(key) is null)
            throw new UserFacingException("That does not look like a Stripe key. Paste a restricted key (rk_live_... or rk_test_...) or a secret key (sk_...) from the Stripe Dashboard, Developers > API keys.");
        byte[] sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllBytes(_path, sealedBytes);
    }

    /// <summary>The key, or null when none is saved or it cannot be decrypted here (another Windows user or computer).</summary>
    public string? Load()
    {
        if (!File.Exists(_path)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Clear()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    /// <summary>"rk_live_...4x7Q", for showing which key is saved without showing it.</summary>
    public string? Hint() => Load() is { } k ? $"{k[..Math.Min(8, k.Length)]}...{k[^4..]}" : null;

    /// <summary>"live" or "test" from the key's prefix; null when it is not a secret or restricted key.</summary>
    public static string? Mode(string key) => key switch
    {
        _ when key.StartsWith("sk_live_", StringComparison.Ordinal) || key.StartsWith("rk_live_", StringComparison.Ordinal) => "live",
        _ when key.StartsWith("sk_test_", StringComparison.Ordinal) || key.StartsWith("rk_test_", StringComparison.Ordinal) => "test",
        _ => null,
    };
}
#pragma warning restore CA1416
