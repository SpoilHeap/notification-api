using Microsoft.EntityFrameworkCore;
using NotificationApi.Application.Retention;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Infrastructure.Persistence;

/// <summary>
/// The retention purge's deletes (AC73), as set-based SQL (<c>ExecuteDelete</c>): no rows are loaded or tracked.
/// Each delete decides in one statement which notifications have no delivery in progress, so the delivery worker,
/// which only works on <c>queued</c>, <c>sending</c> and <c>retrying</c> rows, never has one deleted under it (ADR 0014).
/// A final delivery never becomes unfinished again, so a notification judged complete stays complete.
/// </summary>
internal sealed class RetentionStore(NotificationDbContext db) : IRetentionStore
{
    public async Task<PurgeCounts> PurgeAsync(DateTimeOffset olderThan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var old = db.Notifications.Where(n => n.CreatedAt < olderThan);
        var inFlight = old.Where(n => db.Deliveries.Any(d => d.NotificationId == n.Id && d.Status != DeliveryStatus.Sent && d.Status != DeliveryStatus.Failed));
        var complete = old.Where(n => !db.Deliveries.Any(d => d.NotificationId == n.Id && d.Status != DeliveryStatus.Sent && d.Status != DeliveryStatus.Failed));

        var keptInFlight = await inFlight.CountAsync(cancellationToken);

        // Deliveries first, explicitly: the foreign key would cascade, but this way they are counted.
        var deliveries = await db.Deliveries
            .Where(d => complete.Any(n => n.Id == d.NotificationId))
            .ExecuteDeleteAsync(cancellationToken);
        var notifications = await complete.ExecuteDeleteAsync(cancellationToken);

        var auditEntries = await db.AuditLog
            .Where(e => e.OccurredAt < olderThan)
            .ExecuteDeleteAsync(cancellationToken);

        // Used links are kept, so a link's status stays readable (spec §7).
        var telegramLinks = await db.TelegramLinkTokens
            .Where(l => l.UsedAt == null && l.ExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new PurgeCounts(notifications, deliveries, auditEntries, telegramLinks, keptInFlight);
    }
}
