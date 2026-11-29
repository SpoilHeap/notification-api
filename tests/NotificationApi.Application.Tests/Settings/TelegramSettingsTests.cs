using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Settings;
using NotificationApi.Application.Telegram;
using NotificationApi.Application.Tests.Fakes;
using NotificationApi.Domain.Audit;

namespace NotificationApi.Application.Tests.Settings;

/// <summary>
/// The Telegram part of the Settings page (spec §6 "Bot token" and "Changing the bot", AC70, AC82): checked with
/// getMe, stored encrypted, shown masked with the bot's username, audited without the token.
/// </summary>
public sealed class TelegramSettingsTests
{
    private const string Token = "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    private const string OtherBotToken = "987654321:AAGzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz";
    private const string SameBotNewToken = "123456789:AAFnewnewnewnewnewnewnewnewnewnewne";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
    private readonly InMemorySettings _settings = new();
    private readonly FakeSecretProtector _protector = new();
    private readonly FakeTelegramBotApi _telegram = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly Journal _journal = new();
    private readonly ListLogger<SaveTelegramSettings> _log = new();

    public TelegramSettingsTests()
    {
        _telegram.Bots[Token] = new TelegramBot(123456789, "home_alerts_bot");
        _telegram.Bots[SameBotNewToken] = new TelegramBot(123456789, "home_alerts_bot");
        _telegram.Bots[OtherBotToken] = new TelegramBot(987654321, "other_bot");
    }

    private readonly TelegramBotChanges _changes = new();

    private readonly InMemoryTelegramLinks _links = new();

    private SaveTelegramSettings Save => new(_settings, _protector, new FakeTimeLimitedProtector(_time), _links, _telegram, _journal, new AuditTrail(_audit, _time), _changes, _time, _log);

    private RemoveTelegramSettings Remove => new(_settings, _journal, new AuditTrail(_audit, _time), _changes, _time, NullLogger<RemoveTelegramSettings>.Instance);

    private ReadTelegramBotToken Read => new(_settings, _protector);

    private GetTelegramSettings Get => new(_settings);

    [Fact]
    public async Task Nothing_is_configured_at_first()
    {
        (await Get.HandleAsync(CancellationToken.None)).ShouldBe(new TelegramSettingsView(false, null, null));
        (await Read.HandleAsync(CancellationToken.None)).Error.ShouldBe(TelegramErrors.NotConfigured);
        TelegramErrors.NotConfigured.Message.ShouldBe("Telegram is not configured");
        (await new TelegramChannelConfiguration(_settings).IsConfiguredAsync(CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task AC70_Saving_checks_the_token_with_get_me_stores_it_encrypted_and_shows_it_masked_with_the_bot()
    {
        var result = await SaveAsync($"  {Token} ");

        result.Value.Saved.ShouldBe(new TelegramSettingsView(true, "••••••••Dsaw", "home_alerts_bot"));
        _telegram.GetMeCalls.ShouldBe([Token]);
        var row = _settings.Row.ShouldNotBeNull();
        row.TelegramProtectedBotToken.ShouldNotBeNull().ShouldNotContain(Token);
        (row.TelegramBotTokenHint, row.TelegramBotId, row.TelegramBotUsername).ShouldBe(("Dsaw", 123456789L, "home_alerts_bot"));
        (await Read.HandleAsync(CancellationToken.None)).Value.ShouldBe(new TelegramBotCredentials(Token, 123456789, "home_alerts_bot"));
        (await Get.HandleAsync(CancellationToken.None)).ShouldBe(result.Value.Saved);
        (await new TelegramChannelConfiguration(_settings).IsConfiguredAsync(CancellationToken.None)).ShouldBeTrue();
        _journal.Saves.ShouldBe(1);
    }

    [Fact]
    public async Task Saving_telegram_keeps_the_sms_to_settings()
    {
        await new SaveSmsToSettings(_settings, _protector, _journal, new AuditTrail(_audit, _time), _time, NullLogger<SaveSmsToSettings>.Instance)
            .HandleAsync(RecipientsHarness.Actor, new SaveSmsToSettingsCommand("sms-key-0123456789", "Home"), CancellationToken.None);

        await SaveAsync(Token);
        await Remove.HandleAsync(RecipientsHarness.Actor, CancellationToken.None);

        _settings.Row!.SmsToConfigured.ShouldBeTrue();
        _settings.Row.SmsToSenderId.ShouldBe("Home");
    }

    [Fact]
    public async Task A_token_telegram_rejects_is_refused_with_its_error_and_nothing_is_saved()
    {
        var result = await SaveAsync("111111111:AAWrongWrongWrongWrongWrongWrongWron");

        result.Error.Code.ShouldBe(Error.ValidationCode);
        result.Error.FieldErrors[TelegramFields.BotToken].ShouldBe(["Telegram answered HTTP 401: Unauthorized"]);
        _settings.Row.ShouldBeNull();
        _audit.Entries.ShouldBeEmpty();
        _journal.Saves.ShouldBe(0);
    }

    [Fact]
    public async Task A_timeout_is_refused_too()
    {
        _telegram.GetMeError = TelegramApiErrors.Timeout;

        var result = await SaveAsync(Token);

        result.Error.FieldErrors[TelegramFields.BotToken].ShouldBe(["Telegram did not answer in time."]);
        _settings.Row.ShouldBeNull();
    }

    [Theory]
    [InlineData(null, "The bot token is required.")]
    [InlineData("   ", "The bot token is required.")]
    [InlineData("not-a-token", "That isn't a bot token.")]
    [InlineData("123456789:AAH has spaces", "That isn't a bot token.")]
    [InlineData("123456789:AAH/../../getUpdates", "That isn't a bot token.")]
    [InlineData(":AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw", "That isn't a bot token.")]
    [InlineData("123456789:", "That isn't a bot token.")]
    public async Task A_malformed_token_is_a_field_error_and_telegram_is_not_called(string? token, string expected)
    {
        var result = await SaveAsync(token);

        result.Error.FieldErrors[TelegramFields.BotToken].ShouldHaveSingleItem().ShouldStartWith(expected);
        _telegram.GetMeCalls.ShouldBeEmpty();
        _settings.Row.ShouldBeNull();
    }

    [Fact]
    public async Task A_new_token_for_the_same_bot_replaces_the_old_one_without_a_warning()
    {
        await SaveAsync(Token);

        var result = await SaveAsync(SameBotNewToken);

        result.Value.Saved.ShouldNotBeNull().MaskedBotToken.ShouldBe("••••••••" + SameBotNewToken[^4..]);
        result.Value.NeedsConfirmation.ShouldBeNull();
        (await Read.HandleAsync(CancellationToken.None)).Value.BotToken.ShouldBe(SameBotNewToken);
    }

    [Fact]
    public async Task A_token_for_a_different_bot_needs_confirmation_and_saves_nothing_until_then()
    {
        await SaveAsync(Token);

        var result = await SaveAsync(OtherBotToken);

        var change = result.Value.NeedsConfirmation.ShouldNotBeNull();
        result.Value.Saved.ShouldBeNull();
        (change.PreviousUsername, change.NewUsername, change.NewBotId).ShouldBe(("home_alerts_bot", "other_bot", 987654321L));
        change.PendingToken.ShouldNotContain(OtherBotToken);
        change.ToString().ShouldNotContain(change.PendingToken);
        (await Read.HandleAsync(CancellationToken.None)).Value.BotToken.ShouldBe(Token);
        _audit.Entries.Count.ShouldBe(1);
        _journal.Saves.ShouldBe(1);
    }

    [Fact]
    public async Task Confirming_the_change_saves_the_new_bot_and_audits_it()
    {
        await SaveAsync(Token);
        var change = (await SaveAsync(OtherBotToken)).Value.NeedsConfirmation!;

        var result = await Save.ConfirmAsync(RecipientsHarness.Actor, new ConfirmTelegramBotCommand(change.PendingToken, change.NewBotId), CancellationToken.None);

        result.Value.Saved.ShouldBe(new TelegramSettingsView(true, "••••••••zzzz", "other_bot"));
        (await Read.HandleAsync(CancellationToken.None)).Value.ShouldBe(new TelegramBotCredentials(OtherBotToken, 987654321, "other_bot"));
        _audit.Entries[^1].Summary.ShouldBe("Telegram: bot changed from @home_alerts_bot to @other_bot; linked contacts must link again");
        _audit.Entries[^1].Action.ShouldBe(AuditAction.Update);
    }

    [Fact]
    public async Task A_confirmation_for_another_bot_id_asks_again()
    {
        await SaveAsync(Token);
        var change = (await SaveAsync(OtherBotToken)).Value.NeedsConfirmation!;

        var result = await Save.ConfirmAsync(RecipientsHarness.Actor, new ConfirmTelegramBotCommand(change.PendingToken, 555), CancellationToken.None);

        result.Value.NeedsConfirmation.ShouldNotBeNull();
        (await Read.HandleAsync(CancellationToken.None)).Value.BotToken.ShouldBe(Token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-protected")]
    public async Task An_unreadable_confirmation_is_a_field_error(string? pending)
    {
        var result = await Save.ConfirmAsync(RecipientsHarness.Actor, new ConfirmTelegramBotCommand(pending, 987654321), CancellationToken.None);

        result.Error.FieldErrors[TelegramFields.BotToken].ShouldBe(["The confirmation has expired. Enter the bot token again."]);
        _telegram.GetMeCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_confirmation_works_for_15_minutes()
    {
        await SaveAsync(Token);
        var early = (await SaveAsync(OtherBotToken)).Value.NeedsConfirmation!;
        _time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        (await Save.ConfirmAsync(RecipientsHarness.Actor, new ConfirmTelegramBotCommand(early.PendingToken, early.NewBotId), CancellationToken.None))
            .Value.Saved.ShouldNotBeNull().BotUsername.ShouldBe("other_bot");
        SaveTelegramSettings.ConfirmationLifetime.ShouldBe(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task An_expired_confirmation_asks_for_the_token_again()
    {
        await SaveAsync(Token);
        var change = (await SaveAsync(OtherBotToken)).Value.NeedsConfirmation!;
        _time.Advance(TimeSpan.FromMinutes(15));

        var result = await Save.ConfirmAsync(RecipientsHarness.Actor, new ConfirmTelegramBotCommand(change.PendingToken, change.NewBotId), CancellationToken.None);

        result.Error.FieldErrors[TelegramFields.BotToken].ShouldBe(["The confirmation has expired. Enter the bot token again."]);
        (await Read.HandleAsync(CancellationToken.None)).Value.BotToken.ShouldBe(Token);
    }

    [Fact]
    public async Task A_confirmation_carrying_a_value_protected_for_something_else_is_refused()
    {
        await SaveAsync(Token);

        // E.g. the stored (secrets-protected) token copied into the form.
        var result = await Save.ConfirmAsync(RecipientsHarness.Actor, new ConfirmTelegramBotCommand(_protector.Protect(OtherBotToken), 987654321), CancellationToken.None);

        result.Error.FieldErrors[TelegramFields.BotToken].ShouldBe(["The confirmation has expired. Enter the bot token again."]);
        _telegram.GetMeCalls.ShouldBe([Token]);
    }

    [Fact]
    public async Task Changing_the_bot_deletes_every_unused_link_but_a_new_token_for_the_same_bot_keeps_them()
    {
        await SaveAsync(Token);
        var alice = Domain.Recipients.ContactId.New();
        var bob = Domain.Recipients.ContactId.New();
        var used = Domain.Telegram.TelegramLinkToken.Issue(alice, _time.GetUtcNow(), out _);
        used.Use(_time.GetUtcNow());
        _links.Links.AddRange([used, Domain.Telegram.TelegramLinkToken.Issue(alice, _time.GetUtcNow(), out _), Domain.Telegram.TelegramLinkToken.Issue(bob, _time.GetUtcNow(), out _)]);

        await SaveAsync(SameBotNewToken);
        _links.Links.Count.ShouldBe(3);
        var change = (await SaveAsync(OtherBotToken)).Value.NeedsConfirmation!;
        _links.Links.Count.ShouldBe(3, "nothing changes until the admin confirms");

        await Save.ConfirmAsync(RecipientsHarness.Actor, new ConfirmTelegramBotCommand(change.PendingToken, change.NewBotId), CancellationToken.None);

        _links.Links.ShouldBe([used], "a used link stays, so its status is still readable");
    }

    [Fact]
    public async Task After_removing_the_token_a_different_bot_still_gets_the_warning()
    {
        await SaveAsync(Token);
        (await Remove.HandleAsync(RecipientsHarness.Actor, CancellationToken.None)).ShouldBeTrue();

        (await Get.HandleAsync(CancellationToken.None)).ShouldBe(new TelegramSettingsView(false, null, null));
        (await Read.HandleAsync(CancellationToken.None)).Error.ShouldBe(TelegramErrors.NotConfigured);
        (await SaveAsync(OtherBotToken)).Value.NeedsConfirmation.ShouldNotBeNull();
        (await SaveAsync(Token)).Value.Saved.ShouldNotBeNull().Configured.ShouldBeTrue();
    }

    [Fact]
    public async Task AC82_Changes_are_audited_as_settings_telegram_without_the_token()
    {
        await SaveAsync(Token);
        await SaveAsync(SameBotNewToken);
        await Remove.HandleAsync(RecipientsHarness.Actor, CancellationToken.None);
        await SaveAsync(Token);

        _audit.Entries.Select(e => (e.Action, e.EntityType, e.EntityKey, e.Summary)).ShouldBe(
        [
            (AuditAction.Create, AuditEntityType.Settings, "telegram", "Telegram: bot token set (@home_alerts_bot)"),
            (AuditAction.Update, AuditEntityType.Settings, "telegram", "Telegram: bot token replaced (@home_alerts_bot)"),
            (AuditAction.Delete, AuditEntityType.Settings, "telegram", "Telegram: bot token removed (@home_alerts_bot)"),
            (AuditAction.Create, AuditEntityType.Settings, "telegram", "Telegram: bot token set (@home_alerts_bot)"),
        ]);
        _audit.Entries.ShouldAllBe(e => e.HaUserId == RecipientsHarness.Actor.HaUserId);
        _audit.Entries.ShouldAllBe(e => !e.Summary.Contains("AAH") && !e.Summary.Contains("AAF"));
        _log.Entries.ShouldNotBeEmpty();
        _log.Entries.ShouldAllBe(e => !e.Text.Contains(Token) && !e.Text.Contains(SameBotNewToken));
    }

    [Fact]
    public async Task Saving_and_removing_the_token_restart_the_poller_but_a_refused_token_does_not()
    {
        var change = _changes.NextChange;
        await SaveAsync("111111111:AAWrongWrongWrongWrongWrongWrongWron");
        change.IsCompleted.ShouldBeFalse();

        await SaveAsync(Token);
        change.IsCompleted.ShouldBeTrue();

        change = _changes.NextChange;
        await SaveAsync(OtherBotToken); // needs confirmation: nothing saved
        change.IsCompleted.ShouldBeFalse();

        await Remove.HandleAsync(RecipientsHarness.Actor, CancellationToken.None);
        change.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task Removing_nothing_returns_false()
    {
        (await Remove.HandleAsync(RecipientsHarness.Actor, CancellationToken.None)).ShouldBeFalse();
        _audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unreadable_token_is_reported_not_thrown()
    {
        await SaveAsync(Token);
        _protector.Broken = true;

        (await Read.HandleAsync(CancellationToken.None)).Error.ShouldBe(TelegramErrors.UnreadableToken);
    }

    [Fact]
    public void Credentials_and_commands_never_print_the_token()
    {
        new TelegramBotCredentials(Token, 1, "bot").ToString().ShouldNotContain(Token);
        new SaveTelegramSettingsCommand(Token).ToString().ShouldNotContain(Token);
        new ConfirmTelegramBotCommand("protected:secret", 1).ToString().ShouldNotContain("secret");
        new TelegramOutgoingMessage(1001, "the text", Html: true).ToString().ShouldNotContain("the text");
    }

    [Theory]
    [InlineData("telegram.http_409", 409)]
    [InlineData("telegram.http_401", 401)]
    [InlineData("telegram.timeout", null)]
    [InlineData("telegram.http_x", null)]
    public void The_http_status_of_an_api_error_can_be_read_back(string code, int? expected)
    {
        TelegramApiErrors.HttpStatusOf(new Error(code, "m")).ShouldBe(expected);
        TelegramApiErrors.HttpStatusOf(TelegramApiErrors.Rejected(409, "Conflict")).ShouldBe(409);
    }

    private Task<Result<SaveTelegramOutcome>> SaveAsync(string? token) =>
        Save.HandleAsync(RecipientsHarness.Actor, new SaveTelegramSettingsCommand(token), CancellationToken.None);
}
