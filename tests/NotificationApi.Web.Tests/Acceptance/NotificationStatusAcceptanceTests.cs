using System.Net;
using System.Text.Json;
using NotificationApi.Application.Channels;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Web.Tests.Acceptance;

/// <summary>
/// Spec §4.2 and §12.3 through <c>GET /api/v1/notifications/{id}</c> (AC41): the current state of every delivery,
/// across its lifecycle, with exactly the spec's fields and no PII.
/// </summary>
public sealed class NotificationStatusAcceptanceTests
{
    /// <summary>A fake-clock start with a fractional second, so truncation to the second shows.</summary>
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 16, 15, 20, 250, TimeSpan.Zero);

    private static readonly string[] NotificationKeys = ["notification_id", "priority", "tag", "source", "created_at", "deliveries"];

    private static readonly string[] DeliveryKeys =
        ["delivery_id", "contact", "via", "channel", "status", "attempts", "last_error", "next_attempt_at", "last_attempt_at", "completed_at"];

    private static readonly object ToBob = new { to = new[] { "contact:bob" }, message = "m", priority = "normal" };

    [Fact]
    public async Task AC41_A_queued_notification_has_exactly_the_spec_fields_in_order_with_nulls()
    {
        await using var app = await DeliveryApp.StartAsync(fakeTime: true, start: Start, worker: false);
        await app.SeedFixturesAsync();
        var accepted = await app.NotifyAcceptedAsync(new
        {
            to = new[] { "contact:alice" },
            title = "Front door",
            message = "Door opened",
            priority = "high",
            tag = "front_door_alarm",
            source = "automation.front_door",
        });

        var json = await app.GetNotificationAsync(accepted.NotificationId);

        json.EnumerateObject().Select(p => p.Name).ShouldBe(NotificationKeys);
        json.GetProperty("notification_id").GetString().ShouldBe(accepted.NotificationId);
        json.GetProperty("priority").GetString().ShouldBe("high");
        json.GetProperty("tag").GetString().ShouldBe("front_door_alarm");
        json.GetProperty("source").GetString().ShouldBe("automation.front_door");
        json.GetProperty("created_at").GetString().ShouldBe("2026-11-27T16:15:20Z");
        var deliveries = json.GetProperty("deliveries").EnumerateArray().ToList();
        deliveries.Count.ShouldBe(2);
        foreach (var (delivery, i) in deliveries.Select((d, i) => (d, i)))
        {
            delivery.EnumerateObject().Select(p => p.Name).ShouldBe(DeliveryKeys);
            var expected = accepted.Deliveries[i];
            Describe(delivery).ShouldBe($"{expected.DeliveryId} {expected.Contact} {expected.Via} {expected.Channel} queued 0 - 2026-11-27T16:15:20Z - -");
        }
    }

    [Fact]
    public async Task AC41_Tag_and_source_are_null_when_the_request_had_none()
    {
        await using var app = await DeliveryApp.StartAsync(worker: false);
        await app.SeedFixturesAsync();
        var accepted = await app.NotifyAcceptedAsync(ToBob);

        var json = await app.GetNotificationAsync(accepted.NotificationId);

        json.GetProperty("tag").ValueKind.ShouldBe(JsonValueKind.Null);
        json.GetProperty("source").ValueKind.ShouldBe(JsonValueKind.Null);
        json.GetProperty("priority").GetString().ShouldBe("normal");
        json.GetProperty("created_at").GetString()!.ShouldMatch(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$");
    }

    [Fact]
    public async Task AC41_The_body_has_no_message_title_address_or_provider_id()
    {
        await using var app = await DeliveryApp.StartAsync();
        await app.SeedFixturesAsync();
        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, title = "Secret title", message = "Secret message", priority = "high" });
        await app.WaitForFinalAsync(accepted.NotificationId);

        using var response = await app.GetAsync("/notifications/" + accepted.NotificationId);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        text.ShouldNotContain("Secret");
        text.ShouldNotContain("+353");
        text.ShouldNotContain("telegram-1");
        text.ShouldNotContain("sms-1");
        text.ShouldNotContain("address");
        text.ShouldNotContain("message");
    }

    [Fact]
    public async Task AC41_A_delivery_being_sent_is_sending_with_one_attempt_and_no_next_attempt()
    {
        await using var app = await DeliveryApp.StartAsync(fakeTime: true, start: Start);
        await app.SeedFixturesAsync();
        app.Telegram.Hold = true;
        var accepted = await app.NotifyAcceptedAsync(ToBob);
        await app.WaitForDeliveriesAsync(accepted.NotificationId, d => d.Status == DeliveryStatus.Sending, "the send is held");

        var json = await app.GetNotificationAsync(accepted.NotificationId);

        Describe(json.GetProperty("deliveries")[0]).ShouldEndWith("bob contact:bob telegram sending 1 - - 2026-11-27T16:15:20Z -");
        app.Telegram.ReleaseAll();
    }

    [Fact]
    public async Task AC41_A_retrying_delivery_shows_the_last_error_and_when_it_is_next_due()
    {
        await using var app = await DeliveryApp.StartAsync(fakeTime: true, start: Start);
        await app.SeedFixturesAsync();
        app.Sms.Answer = (_, _) => ChannelResult.Failed("SMS.to answered HTTP 503: Service Unavailable");
        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, message = "m", priority = "high", channels = new[] { "sms" } });
        await app.WaitForDeliveriesAsync(accepted.NotificationId, d => d.Status == DeliveryStatus.Retrying, "attempt 1 failed");

        var delivery = (await app.GetNotificationAsync(accepted.NotificationId)).GetProperty("deliveries")[0];

        delivery.GetProperty("status").GetString().ShouldBe("retrying");
        delivery.GetProperty("attempts").GetInt32().ShouldBe(1);
        delivery.GetProperty("last_error").GetString().ShouldBe("SMS.to answered HTTP 503: Service Unavailable");
        delivery.GetProperty("next_attempt_at").GetString().ShouldBe("2026-11-27T16:15:50Z");
        delivery.GetProperty("last_attempt_at").GetString().ShouldBe("2026-11-27T16:15:20Z");
        delivery.GetProperty("completed_at").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task AC41_A_delivery_sent_after_a_retry_is_sent_with_no_last_error()
    {
        await using var app = await DeliveryApp.StartAsync(fakeTime: true, start: Start);
        await app.SeedFixturesAsync();
        app.Telegram.Answer = (_, n) => n == 1 ? ChannelResult.Failed("flaky") : ChannelResult.Sent("tg-2");
        var accepted = await app.NotifyAcceptedAsync(ToBob);
        await app.WaitForDeliveriesAsync(accepted.NotificationId, d => d.Status == DeliveryStatus.Retrying, "attempt 1 failed");
        app.Time!.Advance(TimeSpan.FromSeconds(30));
        await app.WaitForFinalAsync(accepted.NotificationId);

        var json = await app.GetNotificationAsync(accepted.NotificationId);

        Describe(json.GetProperty("deliveries")[0]).ShouldEndWith("telegram sent 2 - - 2026-11-27T16:15:50Z 2026-11-27T16:15:50Z");
    }

    [Fact]
    public async Task AC41_A_delivery_that_ran_out_of_attempts_is_failed_with_its_error()
    {
        var factory = DeliveryApp.FastRetries(maxRetries: 0);
        await using var app = await DeliveryApp.StartAsync(fakeTime: true, start: Start, factory: factory);
        await app.SeedFixturesAsync();
        app.Telegram.Answer = (_, _) => ChannelResult.Failed("Telegram is down");
        var accepted = await app.NotifyAcceptedAsync(ToBob);
        await app.WaitForFinalAsync(accepted.NotificationId);

        var json = await app.GetNotificationAsync(accepted.NotificationId);

        Describe(json.GetProperty("deliveries")[0]).ShouldEndWith("telegram failed 1 Telegram is down - 2026-11-27T16:15:20Z 2026-11-27T16:15:20Z");
    }

    [Fact]
    public async Task AC41_Deliveries_are_in_the_order_of_the_202_with_their_current_states()
    {
        await using var app = await DeliveryApp.StartAsync(factory: DeliveryApp.FastRetries(maxRetries: 0));
        await app.SeedFixturesAsync();
        await app.GroupAsync("family", "contact:bob", "contact:alice");
        app.Telegram.Answer = (m, _) => m.Address == DeliveryApp.BobChat ? ChannelResult.Failed("blocked") : ChannelResult.Sent("ok");
        var accepted = await app.NotifyAcceptedAsync(new { to = new[] { "group:family", "contact:alice" }, message = "m", priority = "high" });
        await app.WaitForFinalAsync(accepted.NotificationId);

        var deliveries = (await app.GetNotificationAsync(accepted.NotificationId)).GetProperty("deliveries").EnumerateArray().ToList();

        deliveries.Select(d => d.GetProperty("delivery_id").GetString()).ShouldBe(accepted.Deliveries.Select(d => d.DeliveryId));
        deliveries.Select(d => $"{d.GetProperty("contact").GetString()}/{d.GetProperty("via").GetString()}/{d.GetProperty("channel").GetString()}/{d.GetProperty("status").GetString()}")
            .ShouldBe([
                "bob/group:family/telegram/failed",
                "alice/group:family/telegram/sent",
                "alice/group:family/sms/sent",
                "alice/contact:alice/telegram/sent",
                "alice/contact:alice/sms/sent",
            ]);
    }

    [Theory]
    [InlineData("ntf_019ac63f8e407c3a9d1b2e4f5a6b7c8d")] // well-formed, unknown
    [InlineData("nope")]
    [InlineData("NTF_019AC63F8E407C3A9D1B2E4F5A6B7C8D")]
    [InlineData("ntf_019ac63f8e407c3a9d1b2e4f5a6b7c8")]
    [InlineData("dlv_019ac63f8e407c3a9d1b2e4f5a6b7c8d")]
    public async Task AC41_An_unknown_or_malformed_id_returns_404_problem_details(string id)
    {
        await using var app = await DeliveryApp.StartAsync(worker: false);
        await app.SeedFixturesAsync();
        await app.NotifyAcceptedAsync(ToBob);

        using var response = await app.GetAsync("/notifications/" + id);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        json.RootElement.GetProperty("status").GetInt32().ShouldBe(404);
    }

    [Fact]
    public async Task AC41_The_api_token_is_required()
    {
        await using var app = await DeliveryApp.StartAsync(worker: false);
        await app.SeedFixturesAsync();
        var accepted = await app.NotifyAcceptedAsync(ToBob);

        using var none = await app.GetWithTokenAsync("/notifications/" + accepted.NotificationId, token: null);
        using var wrong = await app.GetWithTokenAsync("/notifications/" + accepted.NotificationId, token: "not-the-token");

        none.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>The delivery's values in spec order, <c>-</c> for null.</summary>
    private static string Describe(JsonElement delivery) =>
        string.Join(' ', delivery.EnumerateObject().Select(p => p.Value.ValueKind switch
        {
            JsonValueKind.Null => "-",
            JsonValueKind.Number => p.Value.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => p.Value.GetString(),
        }));
}
