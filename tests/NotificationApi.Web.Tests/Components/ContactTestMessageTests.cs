using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NotificationApi.Application.Common;
using NotificationApi.Application.Recipients;
using NotificationApi.Domain.Recipients;
using NotificationApi.Infrastructure.Persistence;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace NotificationApi.Web.Tests.Components;

/// <summary>
/// <strong>Send test</strong> per channel on the contact page (AC71): through the real SMS.to and Telegram channels
/// (against WireMock), inline, with the provider's answer on the page, audited (AC82), never queued, and behind
/// Ingress and antiforgery (AC80, AC83).
/// </summary>
public sealed class ContactTestMessageTests : IDisposable
{
    private const string Number = "+353861234567";
    private const string ApiKey = "live-key-abcdefghijkl";
    private const long Chat = 734118652;

    private readonly WireMockServer _smsTo = WireMockServer.Start();
    private readonly FakeTelegram _telegram = new();

    [Fact]
    public async Task Without_endpoints_both_buttons_are_disabled_with_a_hint()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);

        var page = await ui.CreateContactAsync("alice", "Alice");

        page.ShouldContain("<button type=\"button\" class=\"secondary\" disabled aria-describedby=\"test-sms-hint\" data-testid=\"test-sms\">Send test SMS…</button>");
        page.ShouldContain("<span class=\"hint\" id=\"test-sms-hint\">Add an SMS number first.</span>");
        page.ShouldContain("<button type=\"submit\" class=\"secondary\" disabled aria-describedby=\"test-telegram-hint\" data-testid=\"test-telegram\">Send test message</button>");
        page.ShouldContain("<span class=\"hint\" id=\"test-telegram-hint\">Link Telegram first.</span>");
    }

    [Fact]
    public async Task With_endpoints_but_no_provider_settings_the_buttons_point_to_settings()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice", Number);
        await LinkTelegramAsync(factory, "alice");

        var page = await ui.GetAsync("/contacts/alice");

        page.ShouldContain("disabled aria-describedby=\"test-sms-hint\" data-testid=\"test-sms\">Send test SMS…</button>");
        page.ShouldContain("<span class=\"hint\" id=\"test-sms-hint\"><a href=\"settings\">Set up SMS.to on Settings first</a>.</span>");
        page.ShouldContain("disabled aria-describedby=\"test-telegram-hint\" data-testid=\"test-telegram\">Send test message</button>");
        page.ShouldContain("<span class=\"hint\" id=\"test-telegram-hint\"><a href=\"settings\">Set the Telegram bot token on Settings first</a>.</span>");
    }

    [Fact]
    public async Task AC71_A_test_sms_asks_for_confirmation_then_sends_inline_and_shows_success()
    {
        AnswerSmsTo(200, """{"message":"Message is queued for sending!","success":true,"message_id":"11ec-832f"}""");
        await using var factory = await StartWithSmsToAsync();
        using var ui = UiClient.For(factory);
        var page = await ui.CreateContactAsync("alice", "Alice", Number);
        page.ShouldContain("<a class=\"button secondary\" href=\"contacts/alice?test=sms\" data-testid=\"test-sms\">Send test SMS…</a>");

        var confirm = WebUtility.HtmlDecode(await ui.GetAsync("/contacts/alice?test=sms"));
        confirm.ShouldContain("data-testid=\"test-sms-confirm\"");
        confirm.ShouldContain("This sends a real SMS to <code>+3538****567</code>, and SMS.to charges for it.");
        _smsTo.LogEntries.ShouldBeEmpty("nothing is sent before the confirmation");

        var html = await PostAsync(ui, "/contacts/alice?test=sms", "test-sms");

        html.ShouldContain("<p class=\"notice success\" role=\"status\" data-testid=\"test-result\">Test SMS sent to +3538****567: SMS.to accepted it.</p>");
        html.ShouldNotContain("data-testid=\"test-sms-confirm\"");
        var request = _smsTo.LogEntries.ShouldHaveSingleItem().RequestMessage!;
        request.Headers!["Authorization"].ShouldBe([$"Bearer {ApiKey}"]);
        request.Body.ShouldBe($$"""{"to":"{{Number}}","message":"Notification API: Test message from Notification API."}""");
        await NothingQueuedAsync(factory);
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).First().ShouldBe("Alice | Send | Contact contact:alice | Test SMS message to +3538****567: sent");
        factory.Logs.Entries.ShouldContain(e => e.Contains("sent a test SMS message to contact:alice (+3538****567): sent", StringComparison.Ordinal));
        factory.Logs.Entries.ShouldNotContain(e => e.Contains(Number, StringComparison.Ordinal) || e.Contains("Test message from Notification API", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC71_An_sms_to_error_is_shown_and_audited()
    {
        AnswerSmsTo(401, """{"message":"Unauthenticated.","success":false}""");
        await using var factory = await StartWithSmsToAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice", Number);

        var html = await PostAsync(ui, "/contacts/alice?test=sms", "test-sms");

        html.ShouldContain("<p class=\"notice error\" role=\"status\" data-testid=\"test-result\">The test SMS to +3538****567 was not sent: SMS.to answered HTTP 401: Unauthenticated.</p>");
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).First()
            .ShouldBe("Alice | Send | Contact contact:alice | Test SMS message to +3538****567: failed (SMS.to answered HTTP 401: Unauthenticated.)");
        await NothingQueuedAsync(factory);
    }

    [Fact]
    public async Task AC71_A_test_telegram_message_is_sent_at_once_and_shows_success()
    {
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice");
        await LinkTelegramAsync(factory, "alice");
        (await ui.GetAsync("/contacts/alice")).ShouldContain("<button type=\"submit\" class=\"secondary\" aria-describedby=\"test-telegram-hint\" data-testid=\"test-telegram\">Send test message</button>");

        var html = await PostAsync(ui, "/contacts/alice", "test-telegram");

        html.ShouldContain("<p class=\"notice success\" role=\"status\" data-testid=\"test-result\">Test message sent: Telegram accepted it.</p>");
        html.ShouldNotContain(Chat.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var sent = _telegram.Sends.ShouldHaveSingleItem();
        sent.GetProperty("chat_id").ToString().ShouldBe(Chat.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sent.GetProperty("text").GetString().ShouldBe("<b>Notification API</b>\nTest message from Notification API.");
        sent.GetProperty("parse_mode").GetString().ShouldBe("HTML");
        await NothingQueuedAsync(factory);
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).First().ShouldBe("Alice | Send | Contact contact:alice | Test Telegram message: sent");
    }

    [Fact]
    public async Task AC71_A_telegram_error_is_shown()
    {
        _telegram.RejectSends(403, "Forbidden: bot was blocked by the user");
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice");
        await LinkTelegramAsync(factory, "alice");

        var html = await PostAsync(ui, "/contacts/alice", "test-telegram");

        html.ShouldContain("<p class=\"notice error\" role=\"status\" data-testid=\"test-result\">The test Telegram message was not sent: Telegram answered HTTP 403: Forbidden: bot was blocked by the user.</p>");
    }

    [Fact]
    public async Task AC71_A_post_for_an_unconfigured_channel_shows_why_and_sends_nothing()
    {
        await using var factory = await StartWithSmsToAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice", Number);
        var form = IntegrationPageTests.ParseForm(await ui.GetAsync("/contacts/alice?test=sms"), "test-sms");
        await ui.SubmitAsync("/settings", "remove-smsto"); // e.g. in another tab

        using var response = await ui.PostFieldsAsync("/contacts/alice?test=sms", form);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .ShouldContain("<p class=\"notice error\" role=\"status\" data-testid=\"test-result\">SMS.to isn&#x27;t set up. Enter its API key on Settings first.</p>");
        _smsTo.LogEntries.ShouldBeEmpty();
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).ShouldNotContain(r => r.StartsWith("Alice | Send", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC71_A_post_for_a_channel_the_contact_has_no_endpoint_for_shows_why_and_sends_nothing()
    {
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice");
        await LinkTelegramAsync(factory, "alice");
        var form = IntegrationPageTests.ParseForm(await ui.GetAsync("/contacts/alice"), "test-telegram");
        await ui.SubmitAsync("/contacts/alice", "remove-telegram");

        using var response = await ui.PostFieldsAsync("/contacts/alice", form);

        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .ShouldContain("<p class=\"notice error\" role=\"status\" data-testid=\"test-result\">Alice isn&#x27;t linked to Telegram yet.</p>");
        _telegram.Sends.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("test-sms", "/contacts/alice?test=sms")]
    [InlineData("test-telegram", "/contacts/alice")]
    public async Task AC83_A_test_without_an_antiforgery_token_is_rejected(string formName, string path)
    {
        AnswerSmsTo(200, """{"success":true,"message_id":"1"}""");
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-smsto", ("SmsTo.ApiKey", ApiKey));
        await ui.CreateContactAsync("alice", "Alice", Number);
        await LinkTelegramAsync(factory, "alice");

        using var response = await ui.PostAsync(path, formName, antiforgery: false);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        _smsTo.LogEntries.ShouldBeEmpty();
        _telegram.Sends.ShouldBeEmpty();
    }

    [Fact]
    public async Task AC80_A_test_cannot_be_sent_from_outside_ingress()
    {
        AnswerSmsTo(200, """{"success":true,"message_id":"1"}""");
        await using var factory = await StartWithSmsToAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice", Number);
        var form = IntegrationPageTests.ParseForm(await ui.GetAsync("/contacts/alice?test=sms"), "test-sms");
        using var client = factory.CreateClient();

        using var request = NotificationApiFactory.IngressRequest(HttpMethod.Post, "/contacts/alice?test=sms", NotificationApiFactory.OtherIp);
        request.Content = new FormUrlEncodedContent(form);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        _smsTo.LogEntries.ShouldBeEmpty();
    }

    public void Dispose()
    {
        _smsTo.Stop();
        _smsTo.Dispose();
        _telegram.Dispose();
    }

    private static async Task<string> PostAsync(UiClient ui, string path, string formName)
    {
        using var response = await ui.PostAsync(path, formName);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, "the outcome is shown in the response");
        return WebUtility.HtmlDecode(html);
    }

    /// <summary>A Telegram endpoint as the linking flow leaves it (that flow has its own tests).</summary>
    private static async Task LinkTelegramAsync(NotificationApiFactory factory, string name)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var contact = (await contacts.FindByHandleAsync(Handle.Contact(name), CancellationToken.None))!;
        contact.LinkTelegram(Chat.ToString(System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.UtcNow);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>No notification or delivery rows: a test bypasses the delivery queue.</summary>
    private static async Task NothingQueuedAsync(NotificationApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        (await db.Notifications.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await db.Deliveries.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    private void AnswerSmsTo(int status, string body) =>
        _smsTo.Given(Request.Create().WithPath("/sms/send").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body));

    private NotificationApiFactory Factory()
    {
        var factory = new NotificationApiFactory();
        factory.Settings["SmsTo:BaseUrl"] = _smsTo.Url!;
        _telegram.UseIn(factory);
        return factory;
    }

    private async Task<NotificationApiFactory> StartWithSmsToAsync()
    {
        var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-smsto", ("SmsTo.ApiKey", ApiKey));
        return factory;
    }

    private async Task<NotificationApiFactory> StartWithBotAsync()
    {
        var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        return factory;
    }
}
