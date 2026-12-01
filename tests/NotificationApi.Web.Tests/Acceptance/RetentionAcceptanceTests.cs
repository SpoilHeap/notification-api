using System.Net;
using NotificationApi.Domain.Notifications;
using NotificationApi.Web.Hosting;
using NotificationApi.Web.Tests.Components;

namespace NotificationApi.Web.Tests.Acceptance;

/// <summary>
/// Spec §12.7 AC73 on fake time, through the real app and its own purge service: after the retention period, old
/// notifications (with their deliveries) and audit entries are gone, newer ones and notifications still being
/// delivered are kept, and <c>GET /notifications/{id}</c> answers 404 for a purged one (spec §4.2).
/// </summary>
public sealed class RetentionAcceptanceTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AC73_The_daily_purge_deletes_what_is_older_than_the_retention_period_and_keeps_newer_and_in_flight_ones()
    {
        await using var app = await DeliveryApp.StartAsync(fakeTime: true, start: Start);
        await app.SeedFixturesAsync();
        using var ui = UiClient.For(app.Factory);
        var time = app.Time!;

        // At the start: a delivered notification, one whose SMS is still being sent, and an audit entry.
        await ui.CreateContactAsync("dave", "Dave");
        var old = await app.NotifyAcceptedAsync(new { to = new[] { "contact:bob" }, message = "old", priority = "normal" });
        await app.WaitForFinalAsync(old.NotificationId);
        app.Sms.Hold = true;
        var inFlight = await app.NotifyAcceptedAsync(new { to = new[] { "contact:alice" }, message = "busy", priority = "high" });
        await app.WaitForDeliveriesAsync(inFlight.NotificationId, d => d.Status is DeliveryStatus.Sent or DeliveryStatus.Sending, "the SMS is held mid-send");

        // 50 s later, before the first purge (a minute after start): a newer notification and audit entry.
        time.Advance(TimeSpan.FromSeconds(50));
        await ui.CreateContactAsync("erin", "Erin");
        var newer = await app.NotifyAcceptedAsync(new { to = new[] { "contact:bob" }, message = "newer", priority = "normal" });
        await app.WaitForFinalAsync(newer.NotificationId);
        PurgeLogs(app).ShouldBeEmpty();

        // The purge runs 30 days (less 1 ms) later: only what was created at the start is older than 30 days.
        time.Advance(TimeSpan.FromDays(30) - TimeSpan.FromMilliseconds(1));
        await TestRequests.WaitUntilAsync(() => PurgeLogs(app).Count > 0, "the purge runs a minute after start");

        PurgeLogs(app).ShouldHaveSingleItem().ShouldContain("deleted 1 notification(s) with 1 delivery(ies), 1 audit entry(ies)");
        PurgeLogs(app).Single().ShouldContain("kept 1 old notification(s) still being delivered");
        using (var response = await app.GetAsync("/notifications/" + old.NotificationId))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        }

        (await app.DeliveriesAsync(old.NotificationId)).ShouldBeEmpty();
        var busy = await app.GetNotificationAsync(inFlight.NotificationId);
        busy.GetProperty("deliveries").EnumerateArray().Select(d => d.GetProperty("status").GetString()).ShouldBe(["sent", "sending"], ignoreOrder: true);
        (await app.GetNotificationAsync(newer.NotificationId)).GetProperty("deliveries").GetArrayLength().ShouldBe(1);
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).ShouldBe(["Alice | Create | Contact contact:erin | Created contact:erin (Erin)"]);
    }

    private static List<string> PurgeLogs(DeliveryApp app) =>
        [.. app.Factory.Logs.Entries.Where(e => e.Contains("Retention purge (30 days", StringComparison.Ordinal))];

    [Fact]
    public void AC73_The_purge_runs_a_minute_after_start_and_then_daily()
    {
        RetentionPurgeService.StartupDelay.ShouldBe(TimeSpan.FromMinutes(1));
        RetentionPurgeService.Interval.ShouldBe(TimeSpan.FromDays(1));
    }
}
