using NotificationApi.Application.Channels;
using NotificationApi.Application.Notifications;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Tests.Notifications;

/// <summary><see cref="GetNotification"/> (spec §4.2, AC41): the current state of each delivery, with no PII.</summary>
public sealed class GetNotificationTests
{
    private readonly DeliveryHarness _h = new();

    private GetNotification Get => new(_h.Store);

    [Fact]
    public async Task AC41_A_queued_notification_has_its_request_values_and_no_attempts_yet()
    {
        _h.Time.Advance(TimeSpan.FromMilliseconds(750)); // 16:15:20.750
        var receipt = await _h.SendAsync(DeliveryHarness.Command(["contact:alice"], "high", tag: "front_door_alarm", source: "automation.front_door"));

        var details = (await Get.HandleAsync(receipt.NotificationId.ToString(), CancellationToken.None)).ShouldNotBeNull();

        (details.NotificationId, details.Priority, details.Tag, details.Source).ShouldBe(
            (receipt.NotificationId.ToString(), "high", "front_door_alarm", "automation.front_door"));
        details.CreatedAt.ShouldBe(new DateTimeOffset(2026, 11, 27, 16, 15, 20, TimeSpan.Zero), "to the second");
        details.Deliveries.Select(d => d.DeliveryId).ShouldBe(receipt.Deliveries.Select(d => d.DeliveryId.ToString()));
        details.Deliveries.ShouldAllBe(d => d.Status == "queued" && d.Attempts == 0 && d.LastError == null
            && d.NextAttemptAt == details.CreatedAt && d.LastAttemptAt == null && d.CompletedAt == null);
        details.Deliveries.Select(d => $"{d.Contact}/{d.Via}/{d.Channel}").ShouldBe(["alice/contact:alice/telegram", "alice/contact:alice/sms"]);
    }

    [Fact]
    public async Task AC41_Tag_and_source_are_null_when_not_sent()
    {
        var receipt = await _h.SendAsync(DeliveryHarness.Command(["contact:bob"]));

        var details = (await Get.HandleAsync(receipt.NotificationId.ToString(), CancellationToken.None)).ShouldNotBeNull();

        (details.Priority, details.Tag, details.Source).ShouldBe(("normal", null, null));
    }

    [Fact]
    public async Task AC41_A_retrying_delivery_shows_the_error_and_when_it_is_next_due()
    {
        _h.Telegram.Answer = (_, _) => ChannelResult.Failed("Telegram answered HTTP 503: call +353861234567");
        var receipt = await _h.SendAsync(DeliveryHarness.Command(["contact:bob"]));
        await _h.RunWorkerOnceAsync();

        var delivery = (await Get.HandleAsync(receipt.NotificationId.ToString(), CancellationToken.None))!.Deliveries.ShouldHaveSingleItem();

        (delivery.Status, delivery.Attempts, delivery.LastError).ShouldBe(("retrying", 1, "Telegram answered HTTP 503: call +3538****567"));
        delivery.LastAttemptAt.ShouldBe(_h.Time.GetUtcNow());
        delivery.NextAttemptAt.ShouldBe(_h.Time.GetUtcNow().AddSeconds(30));
        delivery.CompletedAt.ShouldBeNull();
    }

    [Fact]
    public async Task AC41_A_delivery_sent_after_a_retry_has_no_last_error_and_no_next_attempt()
    {
        _h.Telegram.Answer = (_, n) => n == 1 ? ChannelResult.Failed("flaky") : ChannelResult.Sent("tg-2");
        var receipt = await _h.SendAsync(DeliveryHarness.Command(["contact:bob"]));
        await _h.RunWorkerOnceAsync();
        _h.Time.Advance(TimeSpan.FromSeconds(30));
        await _h.RunWorkerOnceAsync();

        var delivery = (await Get.HandleAsync(receipt.NotificationId.ToString(), CancellationToken.None))!.Deliveries.ShouldHaveSingleItem();

        (delivery.Status, delivery.Attempts, delivery.LastError, delivery.NextAttemptAt).ShouldBe(("sent", 2, (string?)null, (DateTimeOffset?)null));
        delivery.LastAttemptAt.ShouldBe(_h.Time.GetUtcNow());
        delivery.CompletedAt.ShouldBe(_h.Time.GetUtcNow());
    }

    [Fact]
    public async Task AC41_A_failed_delivery_keeps_its_error_and_completion_time()
    {
        _h.Options.MaxRetries = 0;
        _h.Telegram.Answer = (_, _) => ChannelResult.Failed("down");
        var receipt = await _h.SendAsync(DeliveryHarness.Command(["contact:bob"]));
        await _h.RunWorkerOnceAsync();

        var delivery = (await Get.HandleAsync(receipt.NotificationId.ToString(), CancellationToken.None))!.Deliveries.ShouldHaveSingleItem();

        (delivery.Status, delivery.Attempts, delivery.LastError, delivery.NextAttemptAt).ShouldBe(("failed", 1, "down", (DateTimeOffset?)null));
        delivery.CompletedAt.ShouldBe(_h.Time.GetUtcNow());
    }

    [Fact]
    public async Task AC41_Deliveries_follow_their_position_not_the_stored_order()
    {
        var receipt = await _h.SendAsync(DeliveryHarness.Command(["contact:alice", "contact:bob"], "high"));
        _h.Store.Deliveries.Reverse();

        var details = await Get.HandleAsync(receipt.NotificationId.ToString(), CancellationToken.None);

        details!.Deliveries.Select(d => d.DeliveryId).ShouldBe(receipt.Deliveries.Select(d => d.DeliveryId.ToString()));
        NotificationDetails.From(_h.Store.Notifications.Single(), _h.Store.Deliveries).Deliveries.Select(d => d.DeliveryId)
            .ShouldBe(receipt.Deliveries.Select(d => d.DeliveryId.ToString()));
    }

    [Theory]
    [InlineData("ntf_019ac63f8e407c3a9d1b2e4f5a6b7c8d")] // well-formed, unknown
    [InlineData("nope")]
    [InlineData("NTF_019AC63F8E407C3A9D1B2E4F5A6B7C8D")]
    [InlineData("dlv_019ac63f8e407c3a9d1b2e4f5a6b7c8d")]
    [InlineData("")]
    [InlineData(null)]
    public async Task AC41_An_unknown_or_malformed_id_finds_nothing(string? id)
    {
        await _h.SendAsync(DeliveryHarness.Command(["contact:bob"]));

        (await Get.HandleAsync(id, CancellationToken.None)).ShouldBeNull();
    }

    [Theory]
    [InlineData(DeliveryStatus.Queued, "queued")]
    [InlineData(DeliveryStatus.Sending, "sending")]
    [InlineData(DeliveryStatus.Sent, "sent")]
    [InlineData(DeliveryStatus.Retrying, "retrying")]
    [InlineData(DeliveryStatus.Failed, "failed")]
    public void Statuses_have_their_lower_case_wire_names(DeliveryStatus status, string expected) =>
        WireNames.Of(status).ShouldBe(expected);

    [Fact]
    public void An_undefined_status_has_no_wire_name() =>
        Should.Throw<ArgumentOutOfRangeException>(() => WireNames.Of((DeliveryStatus)99));
}
