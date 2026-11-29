using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using NotificationApi.Application.Events;
using NotificationApi.Application.Webhooks;
using NotificationApi.Domain.Audit;
using NotificationApi.Web.Tests.Acceptance;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace NotificationApi.Web.Tests.Hosting;

public sealed class SecretLoggingTests
{
    [Fact]
    public async Task AC74_Logs_never_contain_the_api_token()
    {
        await using var factory = new NotificationApiFactory();
        // Log everything, including framework Debug/Trace output, so nothing can hide below the default level.
        await using var verbose = factory.WithWebHostBuilder(b => b.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Trace)));
        using var client = verbose.CreateClient();
        await verbose.Services.WaitForDiscoveryAsync();
        var token = await verbose.Services.GetApiTokenAsync();

        using (var ok = await client.SendAsync(TestRequests.Api(HttpMethod.Get, "/api/v1/ping", token), TestContext.Current.CancellationToken))
        {
            ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        // Change the last character to another valid one ('A' is itself a possible last character, so don't always use it).
        var wrongToken = token[..^1] + (token[^1] == 'A' ? 'E' : 'A');
        using (var wrong = await client.SendAsync(TestRequests.Api(HttpMethod.Get, "/api/v1/ping", wrongToken), TestContext.Current.CancellationToken))
        {
            wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        factory.Logs.Entries.ShouldNotBeEmpty();
        var prefix = token[..^1];
        factory.Logs.Entries.ShouldNotContain(e => e.Contains(prefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC74_Logs_never_contain_the_telegram_bot_token_which_is_in_every_bot_api_url()
    {
        using var telegram = new FakeTelegram();
        telegram.RejectSends(403, "Forbidden: bot was blocked by the user");
        var factory = DeliveryApp.FastRetries(maxRetries: 0);
        telegram.UseIn(factory);
        // Log everything, including HttpClient and resilience output, so nothing can hide below the default level.
        factory.Settings["Logging:LogLevel:Default"] = "Trace";
        factory.Settings["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace";
        await using var app = await DeliveryApp.StartAsync(channels: false, factory: factory);
        using var ui = Components.UiClient.For(app.Factory);
        await app.SeedFixturesAsync();

        // getMe: a rejected token, then the real one.
        await ui.SubmitInvalidAsync("/settings", "save-telegram", ("Telegram.BotToken", "111111111:AAWrongWrongWrongWrongWrongWrongWron"));
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));

        // sendMessage, rejected.
        var rejected = await app.NotifyAcceptedAsync(new { to = new[] { "contact:bob" }, message = "secret body", priority = "normal" });
        (await app.WaitForFinalAsync(rejected.NotificationId)).Single().Status.ShouldBe(Domain.Notifications.DeliveryStatus.Failed);

        app.Factory.Logs.Entries.ShouldNotBeEmpty();
        app.Factory.Logs.Entries.ShouldContain(e => e.StartsWith("Trace", StringComparison.Ordinal), "Trace logging is on");
        app.Factory.Logs.Entries.ShouldContain(e => e.Contains("Telegram answered HTTP 403", StringComparison.Ordinal));
        app.Factory.Logs.Entries.ShouldNotContain(e => e.Contains(FakeTelegram.Secret, StringComparison.Ordinal));
        app.Factory.Logs.Entries.ShouldNotContain(e => e.Contains("AAWrongWrong", StringComparison.Ordinal));
        app.Factory.Logs.Entries.ShouldNotContain(e => e.Contains("/bot", StringComparison.Ordinal));
        app.Factory.Logs.Entries.ShouldNotContain(e => e.Contains("secret body", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC74_Logs_never_contain_the_bot_token_or_link_tokens_while_polling_and_linking()
    {
        using var telegram = new FakeTelegram();
        var factory = new NotificationApiFactory();
        telegram.UseIn(factory);
        factory.Settings["Logging:LogLevel:Default"] = "Trace";
        factory.Settings["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace";
        await using var app = await DeliveryApp.StartAsync(channels: false, factory: factory);
        using var ui = Components.UiClient.For(app.Factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        await ui.CreateContactAsync("alice", "Alice");

        // getUpdates long polls, a /start that links, a reused token, then a 409 from getUpdates.
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");
        telegram.SendMessageToBot(734118652, $"/start {link.Token}");
        telegram.SendMessageToBot(734118652, $"/start {link.Token}");
        await TestRequests.WaitUntilAsync(() => telegram.Sends.Count == 2, "both answered");
        (await ui.GetAsync("/" + link.StatusPath)).ShouldContain("linked");
        telegram.RejectUpdates(409, "Conflict: terminated by other getUpdates request; make sure that only one bot instance is running");
        await TestRequests.WaitUntilAsync(() => app.Factory.Logs.Entries.Any(e => e.StartsWith("Warning", StringComparison.Ordinal) && e.Contains("409 Conflict", StringComparison.Ordinal)), "the 409 is logged");

        var entries = app.Factory.Logs.Entries;
        entries.ShouldContain(e => e.StartsWith("Trace", StringComparison.Ordinal), "Trace logging is on");
        entries.ShouldContain(e => e.Contains("Linked Telegram for contact:alice", StringComparison.Ordinal));
        entries.ShouldNotContain(e => e.Contains(FakeTelegram.Secret, StringComparison.Ordinal));
        entries.ShouldNotContain(e => e.Contains("/bot", StringComparison.Ordinal));
        entries.ShouldNotContain(e => e.Contains(link.Token, StringComparison.Ordinal));
        entries.ShouldNotContain(e => e.Contains("734118652", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC74_Logs_never_contain_the_webhook_secret_the_webhook_path_or_event_bodies()
    {
        using var ha = WireMockServer.Start();
        ha.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(500));
        await using var factory = new NotificationApiFactory();
        await using var verbose = factory.WithWebHostBuilder(b => b.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Trace)));
        using var client = verbose.CreateClient();
        var token = await verbose.Services.GetApiTokenAsync();
        var secret = TestRequests.NewWebhookSecret();
        const string WebhookPath = "/api/webhook/5ecre7-webhook-id";

        (await client.PutWebhookAsync(token, ha.Url + WebhookPath, secret)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PutWebhookAsync(token, "not a url", secret)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var outcome = await verbose.Services.InScopeAsync<SendTestEvent, HaEventOutcome>(u => u.HandleAsync(new AuditActor("user", "User"), TestContext.Current.CancellationToken));

        outcome.Kind.ShouldBe(HaEventOutcomeKind.Failed);
        factory.Logs.Entries.ShouldContain(e => e.StartsWith("Warning", StringComparison.Ordinal) && e.Contains(outcome.EventId, StringComparison.Ordinal) && e.Contains("500", StringComparison.Ordinal));
        factory.Logs.Entries.ShouldNotContain(e => e.Contains(secret, StringComparison.Ordinal));
        factory.Logs.Entries.ShouldNotContain(e => e.Contains(WebhookPath, StringComparison.Ordinal));
        factory.Logs.Entries.ShouldNotContain(e => e.Contains("\"occurred_at\"", StringComparison.Ordinal));
    }
}
