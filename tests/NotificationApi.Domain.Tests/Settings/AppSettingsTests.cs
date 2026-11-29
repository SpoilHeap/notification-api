using NotificationApi.Domain.Settings;

namespace NotificationApi.Domain.Tests.Settings;

/// <summary>The Telegram part of the settings row (spec §7 "Settings", v1.6).</summary>
public sealed class AppSettingsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Setting_telegram_stores_the_protected_token_and_the_bot()
    {
        var row = AppSettings.CreateDefault(Now);
        row.TelegramConfigured.ShouldBeFalse();

        row.SetTelegram("cipher", "abcd", 123456789, "home_alerts_bot", Now.AddMinutes(1));

        row.TelegramConfigured.ShouldBeTrue();
        (row.TelegramProtectedBotToken, row.TelegramBotTokenHint, row.TelegramBotId, row.TelegramBotUsername, row.UpdatedAt)
            .ShouldBe(("cipher", "abcd", 123456789L, "home_alerts_bot", Now.AddMinutes(1)));
    }

    [Fact]
    public void Clearing_telegram_removes_the_token_but_remembers_the_bot()
    {
        var row = AppSettings.CreateDefault(Now);
        row.ClearTelegram(Now).ShouldBeFalse();
        row.SetTelegram("cipher", "abcd", 123456789, "home_alerts_bot", Now);

        row.ClearTelegram(Now.AddMinutes(1)).ShouldBeTrue();

        row.TelegramConfigured.ShouldBeFalse();
        (row.TelegramProtectedBotToken, row.TelegramBotTokenHint).ShouldBe((null, null));
        (row.TelegramBotId, row.TelegramBotUsername).ShouldBe((123456789L, "home_alerts_bot"));
        row.ClearTelegram(Now).ShouldBeFalse();
    }

    [Fact]
    public void Telegram_and_sms_to_are_independent()
    {
        var row = AppSettings.CreateDefault(Now);
        row.SetSmsTo("sms-cipher", null, "Home", Now);
        row.SetTelegram("cipher", null, 1, "bot_name", Now);

        row.ClearSmsTo(Now);

        row.TelegramConfigured.ShouldBeTrue();
        row.ClearTelegram(Now);
        row.SetSmsTo("sms-cipher", null, null, Now);
        row.SmsToConfigured.ShouldBeTrue();
    }

    [Theory]
    [InlineData("", "bot_name")]
    [InlineData("cipher", "")]
    [InlineData("cipher", "a_username_that_is_far_too_long_for_telegram")]
    public void Invalid_telegram_values_are_rejected(string token, string username)
    {
        Should.Throw<ArgumentException>(() => AppSettings.CreateDefault(Now).SetTelegram(token, null, 1, username, Now));
    }
}
