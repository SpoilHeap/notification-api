using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NotificationApi.Application.Settings;
using NotificationApi.Infrastructure.Persistence;

namespace NotificationApi.Web.Tests.Components;

/// <summary>The Settings page's Telegram section (spec §6 "Bot token", AC70 for Telegram, AC82, AC83, AC74).</summary>
public sealed class TelegramSettingsPageTests : IDisposable
{
    private readonly FakeTelegram _telegram = new();

    [Fact]
    public async Task The_page_shows_telegram_as_not_configured_with_botfather_instructions()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);

        var html = await ui.GetAsync("/settings");

        html.ShouldContain("<h2>Telegram</h2>");
        html.ShouldContain("data-testid=\"telegram-state\">Not configured");
        html.ShouldContain("https://t.me/BotFather");
        html.ShouldNotContain("remove-telegram");
    }

    [Fact]
    public async Task AC70_Saving_checks_the_token_shows_it_masked_with_the_bot_and_stores_it_encrypted()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);

        using (var response = await ui.PostAsync("/settings", "save-telegram", [KeyValuePair.Create("Telegram.BotToken", FakeTelegram.Token)]))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
            response.Headers.Location!.OriginalString.ShouldBe("/settings?saved=telegram");
        }

        var page = WebUtility.HtmlDecode(await ui.GetAsync("/settings?saved=telegram"));
        page.ShouldContain("Telegram bot token saved.");
        page.ShouldContain("data-testid=\"telegram-state\">Configured");
        page.ShouldContain("<code data-testid=\"telegram-token\">••••••••Dsaw</code>");
        page.ShouldContain("data-testid=\"telegram-bot\">@home_alerts_bot</a>");
        page.ShouldContain("href=\"https://t.me/home_alerts_bot\"");
        page.ShouldNotContain(FakeTelegram.Secret);
        _telegram.PathsExceptPolling.ShouldBe([$"/bot{FakeTelegram.Token}/getMe"]);

        await using var scope = factory.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<NotificationDbContext>().Database
            .SqlQueryRaw<string>("SELECT TelegramProtectedBotToken AS Value FROM Settings").SingleAsync(TestContext.Current.CancellationToken);
        stored.ShouldNotContain(FakeTelegram.Secret);
        stored.ShouldStartWith("CfDJ8"); // Data Protection payload
        (await scope.ServiceProvider.GetRequiredService<ReadTelegramBotToken>().HandleAsync(TestContext.Current.CancellationToken))
            .Value.ShouldBe(new TelegramBotCredentials(FakeTelegram.Token, 123456789, "home_alerts_bot"));
    }

    [Fact]
    public async Task A_token_telegram_rejects_shows_telegrams_error_never_echoes_the_token_and_saves_nothing()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);
        const string Wrong = "111111111:AAWrongWrongWrongWrongWrongWrongWron";

        var html = await ui.SubmitInvalidAsync("/settings", "save-telegram", ("Telegram.BotToken", Wrong));

        html.ShouldContain("data-testid=\"error-bot_token\"");
        html.ShouldContain("Telegram answered HTTP 401: Unauthorized");
        html.ShouldNotContain("AAWrongWrong");
        (await ui.GetAsync("/settings")).ShouldContain("data-testid=\"telegram-state\">Not configured");
        (await ui.SubmitInvalidAsync("/settings", "save-telegram", ("Telegram.BotToken", "nonsense"))).ShouldContain("That isn&#x27;t a bot token.");
    }

    [Fact]
    public async Task A_token_for_a_different_bot_asks_for_confirmation_without_putting_the_token_in_the_page()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));

        var warning = await ui.SubmitInvalidAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.OtherBotToken));

        var text = WebUtility.HtmlDecode(warning);
        text.ShouldContain("data-testid=\"telegram-change\"");
        text.ShouldContain("This token is for <strong>@other_bot</strong>, not <strong>@home_alerts_bot</strong>.");
        text.ShouldContain("Switch to @other_bot");
        warning.ShouldNotContain("AAGother");
        (await ui.GetAsync("/settings")).ShouldContain("@home_alerts_bot");

        var form = IntegrationPageTests.ParseForm(warning, "confirm-telegram");
        using var confirmed = await ui.PostFieldsAsync("/settings", form);
        confirmed.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        var page = WebUtility.HtmlDecode(await ui.GetAsync("/settings?saved=telegram"));
        page.ShouldContain("@other_bot");
        page.ShouldContain("••••••••erot");
    }

    [Fact]
    public async Task Remove_clears_the_token()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));

        var page = await ui.SubmitAsync("/settings", "remove-telegram");

        page.ShouldContain("Telegram bot token removed.");
        page.ShouldContain("data-testid=\"telegram-state\">Not configured");
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<ReadTelegramBotToken>().HandleAsync(TestContext.Current.CancellationToken))
            .Error.ShouldBe(TelegramErrors.NotConfigured);
    }

    [Fact]
    public async Task AC82_Telegram_changes_are_audited_with_the_ha_user_and_never_the_token()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        var warning = await ui.SubmitInvalidAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.OtherBotToken));
        (await ui.PostFieldsAsync("/settings", IntegrationPageTests.ParseForm(warning, "confirm-telegram"))).Dispose();
        await ui.SubmitAsync("/settings", "remove-telegram");

        var audit = await ui.GetAsync("/audit");

        AuditLogPageTests.AuditRows(audit).ShouldBe(
        [
            "Alice | Delete | Settings telegram | Telegram: bot token removed (@other_bot)",
            "Alice | Update | Settings telegram | Telegram: bot changed from @home_alerts_bot to @other_bot; linked contacts must link again",
            "Alice | Create | Settings telegram | Telegram: bot token set (@home_alerts_bot)",
        ]);
        audit.ShouldNotContain(FakeTelegram.Secret);
        factory.Logs.Entries.ShouldNotContain(e => e.Contains(FakeTelegram.Secret, StringComparison.Ordinal) || e.Contains("AAGother", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("save-telegram")]
    [InlineData("remove-telegram")]
    public async Task AC83_Telegram_forms_reject_posts_without_an_antiforgery_token(string form)
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));

        using var response = await ui.PostAsync("/settings", form, [KeyValuePair.Create("Telegram.BotToken", FakeTelegram.OtherBotToken)], antiforgery: false);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<ReadTelegramBotToken>().HandleAsync(TestContext.Current.CancellationToken)).Value.BotToken.ShouldBe(FakeTelegram.Token);
    }

    [Fact]
    public async Task AC83_The_confirmation_form_rejects_posts_without_an_antiforgery_token()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        var warning = await ui.SubmitInvalidAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.OtherBotToken));
        var form = IntegrationPageTests.ParseForm(warning, "confirm-telegram");
        form.Remove("__RequestVerificationToken");

        using var response = await ui.PostFieldsAsync("/settings", form);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ui.GetAsync("/settings")).ShouldContain("@home_alerts_bot");
    }

    public void Dispose() => _telegram.Dispose();

    private NotificationApiFactory Factory()
    {
        var factory = new NotificationApiFactory();
        _telegram.UseIn(factory);
        return factory;
    }
}
