using Microsoft.EntityFrameworkCore;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Notifications;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;
using NotificationApi.Infrastructure.Persistence;

namespace NotificationApi.Infrastructure.Tests.Persistence;

/// <summary>
/// The retention purge's deletes on real SQLite (AC73): rows strictly older than the cut-off go, newer ones stay, a
/// notification with a delivery still in progress is kept whole, and only unused expired Telegram links are deleted.
/// </summary>
public sealed class RetentionStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 3, 0, 0, 500, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = Now.AddDays(-30);
    private static readonly RetryPolicy Retries = new(3, TimeSpan.FromSeconds(30));
    private static readonly AuditActor Actor = new("8f7e6d5c4b3a", "Alice Admin");
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AC73_Notifications_just_older_than_the_cutoff_are_deleted_with_their_deliveries_and_newer_ones_kept()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        var older = await AddAsync(database, Cutoff.AddMilliseconds(-1), DeliveryStatus.Sent, DeliveryStatus.Failed);
        var atCutoff = await AddAsync(database, Cutoff, DeliveryStatus.Sent);
        var newer = await AddAsync(database, Cutoff.AddMilliseconds(1), DeliveryStatus.Sent);

        var counts = await PurgeAsync(database);

        counts.ShouldBe(new Application.Retention.PurgeCounts(Notifications: 1, Deliveries: 2, AuditEntries: 0, TelegramLinks: 0, KeptInFlight: 0));
        (await NotificationIdsAsync(database)).ShouldBe([atCutoff, newer], ignoreOrder: true);
        await using var db = database.CreateContext();
        (await db.Deliveries.CountAsync(d => d.NotificationId == older, _ct)).ShouldBe(0);
        (await db.Deliveries.CountAsync(_ct)).ShouldBe(2);
    }

    [Theory]
    [InlineData(DeliveryStatus.Queued)]
    [InlineData(DeliveryStatus.Sending)]
    [InlineData(DeliveryStatus.Retrying)]
    public async Task AC73_An_old_notification_with_a_delivery_in_progress_is_kept_whole(DeliveryStatus inProgress)
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        var busy = await AddAsync(database, Cutoff.AddDays(-100), DeliveryStatus.Sent, inProgress);
        var done = await AddAsync(database, Cutoff.AddDays(-100), DeliveryStatus.Failed);

        var counts = await PurgeAsync(database);

        (counts.Notifications, counts.Deliveries, counts.KeptInFlight).ShouldBe((1, 1, 1));
        (await NotificationIdsAsync(database)).ShouldBe([busy]);
        await using var db = database.CreateContext();
        (await db.Deliveries.Where(d => d.NotificationId == busy).Select(d => d.Status).ToListAsync(_ct))
            .ShouldBe([DeliveryStatus.Sent, inProgress], ignoreOrder: true, "the finished delivery stays with its notification");
        (await db.Deliveries.CountAsync(d => d.NotificationId == done, _ct)).ShouldBe(0);
    }

    [Fact]
    public async Task AC73_Once_the_last_delivery_finishes_the_next_purge_deletes_it()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        var id = await AddAsync(database, Cutoff.AddDays(-1), DeliveryStatus.Retrying);
        (await PurgeAsync(database)).KeptInFlight.ShouldBe(1);

        await using (var db = database.CreateContext())
        {
            var delivery = await db.Deliveries.SingleAsync(_ct);
            delivery.StartAttempt(Now);
            delivery.MarkSent("id", Now);
            await db.SaveChangesAsync(_ct);
        }

        (await PurgeAsync(database)).ShouldBe(new Application.Retention.PurgeCounts(1, 1, 0, 0, 0));
        (await NotificationIdsAsync(database)).ShouldNotContain(id);
    }

    [Fact]
    public async Task AC73_Audit_entries_just_older_than_the_cutoff_are_deleted_and_newer_ones_kept()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        await using (var db = database.CreateContext())
        {
            db.AuditLog.AddRange(
                Entry("older", Cutoff.AddMilliseconds(-1)),
                Entry("much older", Cutoff.AddDays(-300)),
                Entry("at cutoff", Cutoff),
                Entry("newer", Cutoff.AddMilliseconds(1)),
                Entry("today", Now));
            await db.SaveChangesAsync(_ct);
        }

        (await PurgeAsync(database)).AuditEntries.ShouldBe(2);

        await using var check = database.CreateContext();
        (await check.AuditLog.OrderBy(e => e.Id).Select(e => e.Summary).ToListAsync(_ct)).ShouldBe(["at cutoff", "newer", "today"]);
    }

    [Fact]
    public async Task Unused_telegram_links_past_their_expiry_are_deleted_and_used_or_unexpired_ones_kept()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        var alice = Contact.Create(Handle.Contact("alice"), DisplayName.Create("Alice"), Now);
        var expiredJustNow = TelegramLinkToken.Issue(alice.Id, Now - TelegramLinkToken.Lifetime, out _);
        var expiredLongAgo = TelegramLinkToken.Issue(alice.Id, Now.AddDays(-400), out _);
        var stillValid = TelegramLinkToken.Issue(alice.Id, Now - TelegramLinkToken.Lifetime + TimeSpan.FromMilliseconds(1), out _);
        var usedAndExpired = TelegramLinkToken.Issue(alice.Id, Now.AddDays(-400), out _);
        usedAndExpired.Use(Now.AddDays(-400).AddMinutes(1));
        await using (var db = database.CreateContext())
        {
            new ContactRepository(db).Add(alice);
            db.TelegramLinkTokens.AddRange(expiredJustNow, expiredLongAgo, stillValid, usedAndExpired);
            await db.SaveChangesAsync(_ct);
        }

        (await PurgeAsync(database)).TelegramLinks.ShouldBe(2);

        await using var check = database.CreateContext();
        (await check.TelegramLinkTokens.Select(l => l.Id).ToListAsync(_ct)).ShouldBe([stillValid.Id, usedAndExpired.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task An_empty_database_purges_nothing()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);

        (await PurgeAsync(database)).ShouldBe(new Application.Retention.PurgeCounts(0, 0, 0, 0, 0));
    }

    private static AuditEntry Entry(string summary, DateTimeOffset at) =>
        AuditEntry.Record(Actor, AuditAction.Update, AuditEntityType.Contact, "contact:alice", summary, at);

    private async Task<Application.Retention.PurgeCounts> PurgeAsync(SqliteTestDatabase database)
    {
        await using var db = database.CreateContext();
        return await new RetentionStore(db).PurgeAsync(Cutoff, Now, _ct);
    }

    private async Task<List<NotificationId>> NotificationIdsAsync(SqliteTestDatabase database)
    {
        await using var db = database.CreateContext();
        return await db.Notifications.Select(n => n.Id).ToListAsync(_ct);
    }

    /// <summary>A notification created at <paramref name="at"/> with one delivery in each of <paramref name="statuses"/>.</summary>
    private async Task<NotificationId> AddAsync(SqliteTestDatabase database, DateTimeOffset at, params DeliveryStatus[] statuses)
    {
        var notification = Notification.Create("Door", "Opened", Priority.Normal, [], null, null, null, at);
        var deliveries = statuses.Select((status, i) =>
        {
            var delivery = Delivery.Create(notification.Id, i, Handle.Contact("alice"), Handle.Contact("alice"), ChannelType.Sms, "+353861234567", at);
            switch (status)
            {
                case DeliveryStatus.Sending:
                    delivery.StartAttempt(at);
                    break;
                case DeliveryStatus.Sent:
                    delivery.StartAttempt(at);
                    delivery.MarkSent("id", at);
                    break;
                case DeliveryStatus.Retrying:
                    delivery.StartAttempt(at);
                    delivery.RecordFailedAttempt("SMS.to answered HTTP 500: oops", at, Retries);
                    break;
                case DeliveryStatus.Failed:
                    delivery.StartAttempt(at);
                    delivery.Fail("SMS.to answered HTTP 401: Unauthorized", at);
                    break;
            }

            return delivery;
        }).ToList();

        await using var db = database.CreateContext();
        new NotificationRepository(db).Add(notification, deliveries);
        await db.SaveChangesAsync(_ct);
        return notification.Id;
    }
}
