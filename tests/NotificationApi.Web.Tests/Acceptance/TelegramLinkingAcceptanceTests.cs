using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using NotificationApi.Domain.Notifications;
using NotificationApi.Web.Hosting;
using NotificationApi.Web.Tests.Components;

namespace NotificationApi.Web.Tests.Acceptance;

/// <summary>
/// Telegram linking end to end (spec §12.6, AC60–AC63): the contact page, the fake Telegram Bot API on WireMock and
/// the real update poller, with a /start arriving through getUpdates as it does when the person presses Start.
/// </summary>
public sealed class TelegramLinkingAcceptanceTests : IDisposable
{
    private const long AliceChat = 734118652;

    private readonly FakeTelegram _telegram = new();

    [Fact]
    public async Task AC60_An_admin_can_generate_a_telegram_link_and_the_ui_shows_the_link_and_a_qr_code()
    {
        await using var app = await StartAsync();
        using var ui = UiClient.For(app.Factory);
        await ui.CreateContactAsync("alice", "Alice");

        var link = await TelegramLinkPage.CreateAsync(ui, "alice");

        link.Url.ShouldStartWith("https://t.me/home_alerts_bot?start=");
        link.Html.ShouldContain("data-testid=\"telegram-qr\"");
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).First()
            .ShouldStartWith("Alice | Create | TelegramLink contact:alice | Telegram link created for @home_alerts_bot (expires ");
        (await ui.GetAsync("/audit")).ShouldNotContain(link.Token);
        app.Factory.Logs.Entries.ShouldNotContain(e => e.Contains(link.Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC61_Pressing_start_stores_the_endpoint_as_verified_and_the_bot_confirms_within_10_s()
    {
        await using var app = await StartAsync();
        using var ui = UiClient.For(app.Factory);
        await ui.CreateContactAsync("alice", "Alice Smith");
        var revision = await RevisionAsync(app);
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");
        var watch = Stopwatch.StartNew();

        var updateId = _telegram.SendMessageToBot(AliceChat, $"/start {link.Token}");

        await TestRequests.WaitUntilAsync(() => _telegram.Sends.Count > 0, "the bot replies");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        var reply = _telegram.Sends.ShouldHaveSingleItem();
        reply.GetProperty("chat_id").GetInt64().ShouldBe(AliceChat);
        reply.GetProperty("text").GetString().ShouldBe("You're linked as Alice Smith. Notifications from Home Assistant will arrive here.");
        reply.TryGetProperty("parse_mode", out _).ShouldBeFalse("bot replies are plain text");
        var endpoint = (await TelegramLinkPage.EndpointAsync(app.Factory.Services, "alice")).ShouldNotBeNull();
        (endpoint.Address, endpoint.IsVerified).ShouldBe(("734118652", true));
        (await TelegramContactPageTests.GetStatusAsync(app.Factory, "/" + link.StatusPath)).GetProperty("state").GetString().ShouldBe("linked");

        // The update is confirmed with the next offset, and the poller asked only for messages.
        await TestRequests.WaitUntilAsync(() => _telegram.Polls.Any(p => p.TryGetProperty("offset", out var o) && o.GetInt64() == updateId + 1), "the next poll confirms the update");
        _telegram.Polls.ShouldAllBe(p => p.GetProperty("timeout").GetInt32() == 25 && p.GetProperty("allowed_updates").GetArrayLength() == 1);
        _telegram.Paths.ShouldNotContain(p => p.Contains("deleteWebhook", StringComparison.Ordinal));
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).First().ShouldBe("Telegram | Update | Contact contact:alice | Telegram linked");
        (await RevisionAsync(app)).ShouldBe(revision, "endpoint changes don't change the recipients revision (§4.2)");

        // The contact now receives Telegram deliveries at that chat.
        await ui.SubmitAsync("/contacts/alice", "set-routing", ("route-normal", "telegram"));
        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, title = "Door", message = "Opened", priority = "normal" });
        (await app.WaitForFinalAsync(accepted.NotificationId)).Single().Status.ShouldBe(DeliveryStatus.Sent);
        _telegram.Sends[^1].GetProperty("chat_id").GetInt64().ShouldBe(AliceChat);
    }

    [Fact]
    public async Task AC62_A_link_token_is_single_use_and_a_reused_one_gets_a_polite_reply_and_changes_nothing()
    {
        await using var app = await StartAsync();
        using var ui = UiClient.For(app.Factory);
        await ui.CreateContactAsync("alice", "Alice");
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");
        _telegram.SendMessageToBot(AliceChat, $"/start {link.Token}");
        await TestRequests.WaitUntilAsync(() => _telegram.Sends.Count == 1, "linked");

        _telegram.SendMessageToBot(55555, $"/start {link.Token}");

        await TestRequests.WaitUntilAsync(() => _telegram.Sends.Count == 2, "the bot answers the reuse");
        Reply(1).ShouldBe((55555L, "This link has expired or was already used. Ask for a new one."));
        (await TelegramLinkPage.EndpointAsync(app.Factory.Services, "alice"))!.Address.ShouldBe("734118652");
    }

    [Fact]
    public async Task AC62_A_link_token_expires_after_24_h()
    {
        await using var app = await StartAsync(fakeTime: true);
        using var ui = UiClient.For(app.Factory);
        await ui.CreateContactAsync("alice", "Alice");
        var stale = await TelegramLinkPage.CreateAsync(ui, "alice");
        var fresh = await TelegramLinkPage.CreateAsync(ui, "alice"); // replaces stale
        app.Time!.Advance(TimeSpan.FromHours(24));

        _telegram.SendMessageToBot(AliceChat, $"/start {fresh.Token}");
        _telegram.SendMessageToBot(AliceChat, $"/start {stale.Token}");

        // The jump also timed out the long poll in flight (its timeout runs on the same clock), so let the backoff pass.
        for (var i = 0; i < 200 && _telegram.Sends.Count < 2; i++)
        {
            app.Time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        _telegram.Sends.Count.ShouldBe(2, "the bot answers both");
        Reply(0).ShouldBe((AliceChat, "This link has expired or was already used. Ask for a new one."));
        Reply(1).ShouldBe((AliceChat, "This link has expired or was already used. Ask for a new one."));
        (await TelegramLinkPage.EndpointAsync(app.Factory.Services, "alice")).ShouldBeNull();
        (await TelegramContactPageTests.GetStatusAsync(app.Factory, "/" + fresh.StatusPath)).GetProperty("state").GetString().ShouldBe("expired");
    }

    [Fact]
    public async Task AC63_Re_linking_a_contact_replaces_their_previous_telegram_chat_id()
    {
        await using var app = await StartAsync();
        using var ui = UiClient.For(app.Factory);
        await ui.CreateContactAsync("alice", "Alice");
        _telegram.SendMessageToBot(AliceChat, $"/start {(await TelegramLinkPage.CreateAsync(ui, "alice")).Token}");
        await TestRequests.WaitUntilAsync(() => _telegram.Sends.Count == 1, "linked");
        await ui.SubmitAsync("/contacts/alice", "set-routing", ("route-normal", "telegram"));

        (await ui.GetAsync("/contacts/alice")).ShouldContain(">Re-link Telegram</button>");
        _telegram.SendMessageToBot(99887766, $"/start {(await TelegramLinkPage.CreateAsync(ui, "alice")).Token}");
        await TestRequests.WaitUntilAsync(() => _telegram.Sends.Count == 2, "re-linked");

        Reply(1).ShouldBe((99887766L, "You're linked as Alice. Notifications from Home Assistant will arrive here."));
        (await TelegramLinkPage.EndpointAsync(app.Factory.Services, "alice"))!.Address.ShouldBe("99887766");
        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, message = "m", priority = "normal" });
        (await app.WaitForFinalAsync(accepted.NotificationId)).Single().Status.ShouldBe(DeliveryStatus.Sent);
        _telegram.Sends[^1].GetProperty("chat_id").GetInt64().ShouldBe(99887766);
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).First().ShouldBe("Telegram | Update | Contact contact:alice | Telegram re-linked: the previous chat was replaced");
    }

    [Fact]
    public async Task Messages_in_groups_are_ignored_and_other_messages_get_the_help_reply()
    {
        await using var app = await StartAsync();
        using var ui = UiClient.For(app.Factory);
        await ui.CreateContactAsync("alice", "Alice");
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");

        _telegram.SendMessageToBot(-1001234567890, $"/start@home_alerts_bot {link.Token}", "supergroup");
        var last = _telegram.SendMessageToBot(AliceChat, "/start");

        await TestRequests.WaitUntilAsync(() => _telegram.Sends.Count == 1, "the private message is answered");
        await TestRequests.WaitUntilAsync(() => _telegram.Polls.Any(p => p.TryGetProperty("offset", out var o) && o.GetInt64() == last + 1), "both updates are confirmed");
        Reply(0).ShouldBe((AliceChat, "This bot sends notifications from Home Assistant. To receive them, open the link you were given."));
        (await TelegramLinkPage.EndpointAsync(app.Factory.Services, "alice")).ShouldBeNull();
    }

    public void Dispose() => _telegram.Dispose();

    private (long ChatId, string? Text) Reply(int index)
    {
        var send = _telegram.Sends[index];
        return (send.GetProperty("chat_id").GetInt64(), send.GetProperty("text").GetString());
    }

    private static async Task<string> RevisionAsync(DeliveryApp app)
    {
        using var response = await app.GetAsync("/recipients");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return json.RootElement.GetProperty("revision").GetString()!;
    }

    /// <summary>The app with the real Telegram channel and poller against the fake Bot API, and a bot token saved.</summary>
    private async Task<DeliveryApp> StartAsync(bool fakeTime = false)
    {
        var factory = new NotificationApiFactory();
        _telegram.UseIn(factory);
        // The fake clock jumps a day, which would also run the retention purge (AC73) and delete the expired link whose
        // status AC62 reads. The purge has its own tests.
        factory.TestServices.Add(services =>
            services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(RetentionPurgeService))));
        var app = await DeliveryApp.StartAsync(fakeTime: fakeTime, channels: false, factory: factory);
        using var ui = UiClient.For(app.Factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        return app;
    }
}
