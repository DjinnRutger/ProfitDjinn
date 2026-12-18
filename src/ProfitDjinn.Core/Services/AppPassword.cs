using System.Security.Cryptography;
using System.Text;
using ProfitDjinn.Core.Data;

namespace ProfitDjinn.Core.Services;

/// <summary>
/// The optional app password, asked for when ProfitDjinn starts. Off until one is set.
/// Stored as "pbkdf2_sha256$iterations$salt$hash" (base64), using .NET's built-in PBKDF2,
/// so no extra library is needed. It keeps casual eyes out on a shared PC; it does not
/// encrypt the database file.
///
/// 2.12: it can also be a PIN of 4 to 8 digits. One rule covers both: at least 8 characters of
/// anything, or 4 to 8 digits. Nothing records which kind it is (no new setting, so 1.x and the
/// settings rows it expects are unchanged); the lock screen asks for "password or PIN".
/// </summary>
public sealed class AppPassword
{
    private const int Iterations = 210_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    public const int MinimumLength = 8;
    public const int PinMinimum = 4;
    public const int PinMaximum = 8;

    private readonly SettingsService _settings;

    public AppPassword(SettingsService settings) => _settings = settings;

    public bool IsSet => _settings.Get(SettingKeys.AppPasswordHash).Length > 0;

    public bool Verify(string password)
    {
        string stored = _settings.Get(SettingKeys.AppPasswordHash);
        if (stored.Length == 0) return true;
        return Matches(stored, password ?? "");
    }

    /// <summary>Sets or changes the password. Changing it requires the current one.</summary>
    public void Set(string? current, string newPassword, string confirm)
    {
        if (IsSet && !Verify(current ?? "")) throw new UserFacingException("Current password is incorrect.");
        if (Problem(newPassword) is { } problem) throw new UserFacingException(problem);
        if (newPassword != confirm) throw new UserFacingException("Passwords do not match.");
        if (IsSet && current == newPassword) throw new UserFacingException("New password must be different from the current one.");
        _settings.Set(SettingKeys.AppPasswordHash, Hash(newPassword));
    }

    /// <summary>
    /// Why the new password or PIN can't be used, or null when it can: at least 8 characters,
    /// or a PIN of 4 to 8 digits (0-9 only).
    /// </summary>
    public static string? Problem(string? newPassword)
    {
        string p = newPassword ?? "";
        if (p.Length >= MinimumLength) return null;
        if (IsPin(p)) return null;
        if (p.Length > 0 && p.All(char.IsAsciiDigit))
            return $"A PIN must be {PinMinimum} to {PinMaximum} digits.";
        return $"Use at least {MinimumLength} characters, or a PIN of {PinMinimum} to {PinMaximum} digits.";
    }

    /// <summary>True for 4 to 8 digits, 0-9 only.</summary>
    public static bool IsPin(string? value) =>
        value is { Length: >= PinMinimum and <= PinMaximum } && value.All(char.IsAsciiDigit);

    // ------------------------------------------------------------------ idle lock (2.16)

    public const int DefaultIdleMinutes = 15;

    /// <summary>The choices Settings offers; 0 is Never.</summary>
    public static readonly int[] IdleChoices = { 5, 10, 15, 30, 60, 0 };

    /// <summary>Minutes without input before the app locks itself; 0 = never. An odd stored value reads as the default.</summary>
    public int IdleMinutes =>
        int.TryParse(_settings.Get(SettingKeys.LockIdleMinutes, DefaultIdleMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture)).Trim(),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int m) && m <= 1440 ? m : DefaultIdleMinutes;

    /// <summary>True when the app should lock now: a password or PIN is set, idle lock is on, and the idle time has run out.</summary>
    public static bool IdleLockDue(bool passwordSet, int minutes, TimeSpan idle) =>
        passwordSet && minutes > 0 && idle >= TimeSpan.FromMinutes(minutes);

    /// <summary>Turns the password off. Requires the current one.</summary>
    public void Remove(string current)
    {
        if (!Verify(current)) throw new UserFacingException("Current password is incorrect.");
        _settings.Set(SettingKeys.AppPasswordHash, "");
    }

    internal static string Hash(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"pbkdf2_sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    internal static bool Matches(string stored, string password)
    {
        string[] parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2_sha256" || !int.TryParse(parts[1], out int iterations)) return false;
        try
        {
            byte[] salt = Convert.FromBase64String(parts[2]);
            byte[] expected = Convert.FromBase64String(parts[3]);
            byte[] actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
