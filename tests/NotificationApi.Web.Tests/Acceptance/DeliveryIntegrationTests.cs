using System.Diagnostics;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NotificationApi.Application.Common;
using NotificationApi.Application.Notifications;
using NotificationApi.Domain.Notifications;
using NotificationApi.Web.Tests.Components;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace NotificationApi.Web.Tests.Acceptance;

/// <summary>Integration-level criteria (spec §12 "I"): AC13, AC22, AC23, and the real Telegram channel (spec §6, AC01, AC02, AC24).</summary>
public sealed class DeliveryIntegrationTests
{
    [Fact]
    public async Task AC13_Notify_answers_within_500_ms_p95_whatever_the_provider_latency()
    {
        await using var app = await DeliveryApp.StartAsync();
        await app.SeedFixturesAsync();
        app.Telegram.Delay = TimeSpan.FromSeconds(3);
        app.Sms.Delay = TimeSpan.FromSeconds(3);
        var body = new { to = new[] { "contact:alice", "contact:bob" }, message = "m", priority = "high" };
        await app.NotifyAcceptedAsync(body); // warm-up

        var timings = new List<TimeSpan>();
        for (var i = 0; i < 20; i++)
        {
            var watch = Stopwatch.StartNew();
            using var response = await app.NotifyAsync(body);
            watch.Stop();
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            timings.Add(watch.Elapsed);
        }

        var p95 = timings.Order().ElementAt((int)Math.Ceiling(timings.Count * 0.95) - 1);
        p95.ShouldBeLessThan(TimeSpan.FromMilliseconds(500), $"timings: {string.Join(", ", timings.Select(t => (int)t.TotalMilliseconds))} ms");
        app.Telegram.Calls.ShouldBeGreaterThan(0, "the slow sends ran in the background");
    }

    [Fact]
    public async Task AC22_Sms_to_accepting_a_message_makes_the_delivery_sent_and_stores_its_message_id()
    {
        using var smsTo = WireMockServer.Start();
        smsTo.Given(Request.Create().WithPath("/sms/send").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody("""{"message":"Message is queued for sending! Please check report for update","success":true,"message_id":"11ec-832f-a6f3fcfe-9fea-02420a0002ab"}"""));
        var factory = new NotificationApiFactory();
        factory.Settings["SmsTo:BaseUrl"] = smsTo.Url!;
        await using var app = await DeliveryApp.StartAsync(channels: false, factory: factory);
        await app.SeedFixturesAsync();
        using (var ui = UiClient.For(app.Factory))
        {
            await ui.SubmitAsync("/settings", "save-smsto", ("SmsTo.ApiKey", "live-key-abcdefghijkl"), ("SmsTo.SenderId", "Home"));
        }

        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, title = "Door", message = "Opened", priority = "normal", channels = new[] { "sms" } });

        var delivery = (await app.WaitForFinalAsync(accepted.NotificationId)).ShouldHaveSingleItem();
        (delivery.Status, delivery.Attempts, delivery.ProviderMessageId).ShouldBe((DeliveryStatus.Sent, 1, "11ec-832f-a6f3fcfe-9fea-02420a0002ab"));
        var request = smsTo.LogEntries.ShouldHaveSingleItem().RequestMessage!;
        request.Headers!["Authorization"].ShouldBe(["Bearer live-key-abcdefghijkl"]);
        request.Body.ShouldBe("""{"to":"+353861234567","message":"Door: Opened","sender_id":"Home"}""");
    }

    [Fact]
    public async Task An_sms_with_sms_to_not_configured_fails_with_a_clear_error()
    {
        var factory = DeliveryApp.FastRetries(maxRetries: 0);
        factory.Settings["SmsTo:BaseUrl"] = "http://127.0.0.1:1/";
        await using var app = await DeliveryApp.StartAsync(channels: false, factory: factory);
        await app.SeedFixturesAsync();

        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, message = "m", priority = "normal", channels = new[] { "sms" } });

        var delivery = (await app.WaitForFinalAsync(accepted.NotificationId)).ShouldHaveSingleItem();
        (delivery.Status, delivery.LastError).ShouldBe((DeliveryStatus.Failed, "SMS.to is not configured"));
    }

    [Fact]
    public async Task AC01_AC24_Telegram_gets_the_escaped_html_message_through_send_message_and_its_message_id_is_stored()
    {
        using var telegram = new FakeTelegram();
        var factory = new NotificationApiFactory();
        telegram.UseIn(factory);
        await using var app = await DeliveryApp.StartAsync(channels: false, factory: factory);
        await app.SeedFixturesAsync();
        using (var ui = UiClient.For(app.Factory))
        {
            await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        }

        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, title = "Door <b>& co", message = "<script>alert(1)</script>", priority = "normal" });

        accepted.Routes.ShouldBe(["alice/contact:alice/telegram"]);
        var delivery = (await app.WaitForFinalAsync(accepted.NotificationId)).ShouldHaveSingleItem();
        (delivery.Status, delivery.Attempts, delivery.ProviderMessageId).ShouldBe((DeliveryStatus.Sent, 1, "4242"));
        var send = telegram.Sends.ShouldHaveSingleItem();
        send.GetRawText().ShouldBe("""{"chat_id":1001,"text":"<b>Door &lt;b&gt;&amp; co</b>\n&lt;script&gt;alert(1)&lt;/script&gt;","parse_mode":"HTML","link_preview_options":{"is_disabled":true}}""");
        telegram.Paths.ShouldContain($"/bot{FakeTelegram.Token}/sendMessage");
    }

    [Fact]
    public async Task AC02_High_priority_sends_through_the_real_telegram_channel_and_sms_to()
    {
        using var telegram = new FakeTelegram();
        using var smsTo = WireMockServer.Start();
        smsTo.Given(Request.Create().WithPath("/sms/send").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("""{"success":true,"message_id":"sms-1"}"""));
        var factory = new NotificationApiFactory();
        telegram.UseIn(factory);
        factory.Settings["SmsTo:BaseUrl"] = smsTo.Url!;
        await using var app = await DeliveryApp.StartAsync(channels: false, factory: factory);
        await app.SeedFixturesAsync();
        using (var ui = UiClient.For(app.Factory))
        {
            await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
            await ui.SubmitAsync("/settings", "save-smsto", ("SmsTo.ApiKey", "live-key-abcdefghijkl"));
        }

        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, message = "Alarm", priority = "high" });

        var deliveries = await app.WaitForFinalAsync(accepted.NotificationId);
        deliveries.Select(d => (d.Channel, d.Status, d.ProviderMessageId)).ShouldBe([(ChannelType.Telegram, DeliveryStatus.Sent, "4242"), (ChannelType.Sms, DeliveryStatus.Sent, "sms-1")]);
        telegram.Sends.ShouldHaveSingleItem().GetProperty("text").GetString().ShouldBe("Alarm");
    }

    [Fact]
    public async Task A_long_telegram_message_arrives_cut_to_4096_characters()
    {
        using var telegram = new FakeTelegram();
        var factory = new NotificationApiFactory();
        telegram.UseIn(factory);
        await using var app = await DeliveryApp.StartAsync(channels: false, factory: factory);
        await app.SeedFixturesAsync();
        using (var ui = UiClient.For(app.Factory))
        {
            await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        }

        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:bob" }, title = new string('T', 200), message = new string('&', 4000), priority = "normal" });

        (await app.WaitForFinalAsync(accepted.NotificationId)).Single().Status.ShouldBe(DeliveryStatus.Sent);
        var text = telegram.Sends.Single().GetProperty("text").GetString()!;
        WebUtility.HtmlDecode(text.Replace("<b>", "", StringComparison.Ordinal).Replace("</b>", "", StringComparison.Ordinal)).Length.ShouldBe(4096);
        text.ShouldEndWith("&amp;…");
    }

    [Fact]
    public async Task A_telegram_error_is_retried_and_stored_and_no_token_means_not_configured()
    {
        using var telegram = new FakeTelegram();
        telegram.RejectSends(403, "Forbidden: bot was blocked by the user");
        var factory = DeliveryApp.FastRetries(maxRetries: 1);
        telegram.UseIn(factory);
        await using var app = await DeliveryApp.StartAsync(channels: false, factory: factory);
        await app.SeedFixturesAsync();

        var unconfigured = await app.NotifyAcceptedAsync(new { to = new[] { "contact:bob" }, message = "m", priority = "normal" });
        var first = (await app.WaitForFinalAsync(unconfigured.NotificationId)).Single();
        (first.Status, first.Attempts, first.LastError).ShouldBe((DeliveryStatus.Failed, 2, "Telegram is not configured"));
        telegram.Sends.ShouldBeEmpty();

        using (var ui = UiClient.For(app.Factory))
        {
            await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        }

        var blocked = await app.NotifyAcceptedAsync(new { to = new[] { "contact:bob" }, message = "m", priority = "normal" });
        var second = (await app.WaitForFinalAsync(blocked.NotificationId)).Single();
        (second.Status, second.Attempts, second.LastError).ShouldBe((DeliveryStatus.Failed, 2, "Telegram answered HTTP 403: Forbidden: bot was blocked by the user"));
        telegram.Sends.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AC23_After_a_restart_queued_and_retrying_deliveries_are_sent_once_and_an_interrupted_send_is_not_repeated()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), "notification-api-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string queued, retrying, interrupted;
            await using (var before = await DeliveryApp.StartAsync(worker: false, factory: new NotificationApiFactory { DataPath = dataPath, DeleteDataOnDispose = false }))
            {
                await before.SeedFixturesAsync();
                queued = (await before.NotifyAcceptedAsync(new { to = new[] { "contact:bob" }, message = "queued", priority = "normal" })).NotificationId;
                retrying = (await before.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, message = "retrying", priority = "normal" })).NotificationId;
                interrupted = (await before.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, message = "interrupted", priority = "normal", channels = new[] { "sms" } })).NotificationId;

                // As the worker would have left them: one attempt failed (retry due shortly), one cut off mid-send.
                await before.InScopeAsync(async sp =>
                {
                    var repository = sp.GetRequiredService<INotificationRepository>();
                    var now = DateTimeOffset.UtcNow;
                    var retry = (await repository.ListDeliveriesAsync(Id(retrying), CancellationToken.None)).Single();
                    retry.StartAttempt(now);
                    retry.RecordFailedAttempt("Telegram timed out", now, new RetryPolicy(3, TimeSpan.FromMilliseconds(200)));
                    (await repository.ListDeliveriesAsync(Id(interrupted), CancellationToken.None)).Single().StartAttempt(now);
                    await sp.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
                });
                before.Telegram.Calls.ShouldBe(0);
            }

            await using var after = await DeliveryApp.StartAsync(factory: new NotificationApiFactory { DataPath = dataPath, DeleteDataOnDispose = false });

            (await after.WaitForFinalAsync(queued)).Single().ShouldSatisfyAllConditions(d => d.Status.ShouldBe(DeliveryStatus.Sent), d => d.Attempts.ShouldBe(1));
            (await after.WaitForFinalAsync(retrying)).Single().ShouldSatisfyAllConditions(d => d.Status.ShouldBe(DeliveryStatus.Sent), d => d.Attempts.ShouldBe(2));
            var cutOff = (await after.WaitForFinalAsync(interrupted)).Single();
            (cutOff.Status, cutOff.Attempts, cutOff.LastError).ShouldBe((DeliveryStatus.Failed, 1, RecoverInterruptedDeliveries.InterruptedError));
            await Task.Delay(300, TestContext.Current.CancellationToken);
            after.Telegram.Sent.Select(m => m.Body).Order().ToList().ShouldBe(["queued", "retrying"], "each sent exactly once");
            after.Sms.Sent.ShouldBeEmpty("the interrupted send is never repeated");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dataPath))
            {
                Directory.Delete(dataPath, recursive: true);
            }
        }

        static NotificationId Id(string text) => NotificationId.TryParse(text, out var id) ? id : throw new FormatException(text);
    }
}
