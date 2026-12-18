using ProfitDjinn.Core;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Services;
using Xunit;

namespace ProfitDjinn.Tests;

/// <summary>2.12: the app password can be 8+ characters or a 4 to 8 digit PIN.</summary>
public class AppPasswordTests
{
    private static Store NewStore() => new(Fixture.TempPaths());

    [Theory]
    [InlineData("1234")]
    [InlineData("000000")]
    [InlineData("12345678")]
    [InlineData("password")]
    [InlineData("abc 1234 xyz")]
    [InlineData("123456789")]          // 9 digits: long enough to be a password
    public void Accepted(string value) => Assert.Null(AppPassword.Problem(value));

    [Theory]
    [InlineData("", "Use at least 8 characters, or a PIN of 4 to 8 digits.")]
    [InlineData("123", "A PIN must be 4 to 8 digits.")]
    [InlineData("12a4", "Use at least 8 characters, or a PIN of 4 to 8 digits.")]
    [InlineData("passwd", "Use at least 8 characters, or a PIN of 4 to 8 digits.")]
    [InlineData("12 34", "Use at least 8 characters, or a PIN of 4 to 8 digits.")]
    [InlineData("\u0661\u0662\u0663\u0664", "Use at least 8 characters, or a PIN of 4 to 8 digits.")]   // Arabic-Indic digits are not 0-9
    public void Refused(string value, string message) => Assert.Equal(message, AppPassword.Problem(value));

    [Fact]
    public void A_pin_can_be_set_verified_changed_and_removed()
    {
        var s = NewStore();
        Assert.False(s.Password.IsSet);
        s.Password.Set(null, "4821", "4821");
        Assert.True(s.Password.IsSet);
        Assert.True(s.Password.Verify("4821"));
        Assert.False(s.Password.Verify("4822"));
        Assert.False(s.Password.Verify("04821"));

        // A PIN can be changed to a password and back.
        s.Password.Set("4821", "long enough pass", "long enough pass");
        Assert.True(s.Password.Verify("long enough pass"));
        s.Password.Set("long enough pass", "90210", "90210");
        Assert.True(s.Password.Verify("90210"));

        s.Password.Remove("90210");
        Assert.False(s.Password.IsSet);
    }

    [Fact]
    public void Setting_a_pin_adds_no_settings_row()
    {
        var s = NewStore();
        int before = s.Settings.All().Count();
        s.Password.Set(null, "4821", "4821");
        Assert.Equal(before, s.Settings.All().Count());
    }

    [Fact]
    public void Refusals_keep_the_old_value()
    {
        var s = NewStore();
        s.Password.Set(null, "4821", "4821");
        Assert.Equal("Current password is incorrect.", Assert.Throws<UserFacingException>(() => s.Password.Set("1111", "5555", "5555")).Message);
        Assert.Equal("A PIN must be 4 to 8 digits.", Assert.Throws<UserFacingException>(() => s.Password.Set("4821", "123", "123")).Message);
        Assert.Equal("Passwords do not match.", Assert.Throws<UserFacingException>(() => s.Password.Set("4821", "5555", "5556")).Message);
        Assert.True(s.Password.Verify("4821"));
    }

    // 2.16: idle lock.
    [Fact]
    public void Idle_lock_defaults_to_15_minutes_and_reads_odd_values_as_the_default()
    {
        var s = NewStore();
        Assert.Equal("15", s.Settings.Get(SettingKeys.LockIdleMinutes));
        Assert.Equal(15, s.Password.IdleMinutes);
        s.Settings.Set(SettingKeys.LockIdleMinutes, "0");
        Assert.Equal(0, s.Password.IdleMinutes);
        s.Settings.Set(SettingKeys.LockIdleMinutes, "30");
        Assert.Equal(30, s.Password.IdleMinutes);
        foreach (var odd in new[] { "", "abc", "-5", "99999" })
        {
            s.Settings.Set(SettingKeys.LockIdleMinutes, odd);
            Assert.Equal(15, s.Password.IdleMinutes);
        }
        Assert.Contains(15, AppPassword.IdleChoices);
        Assert.Contains(0, AppPassword.IdleChoices);
    }

    [Theory]
    [InlineData(true, 15, 14.9, false)]
    [InlineData(true, 15, 15, true)]
    [InlineData(true, 5, 60, true)]
    [InlineData(false, 15, 60, false)]   // no password: never locks
    [InlineData(true, 0, 600, false)]    // Never
    public void Idle_lock_is_due_only_with_a_password_and_after_the_minutes(bool set, int minutes, double idle, bool due) =>
        Assert.Equal(due, AppPassword.IdleLockDue(set, minutes, TimeSpan.FromMinutes(idle)));
}
