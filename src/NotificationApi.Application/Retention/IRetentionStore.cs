namespace NotificationApi.Application.Retention;

/// <summary>Set-based deletes for the retention purge (AC73). Implemented in Infrastructure.</summary>
public interface IRetentionStore
{
    /// <summary>
    /// Deletes, in one transaction: notifications created before <paramref name="olderThan"/> whose deliveries are all
    /// final (<c>sent</c> or <c>failed</c>), with those deliveries; audit entries from before
    /// <paramref name="olderThan"/>; and unused Telegram link tokens expired by <paramref name="now"/>. A notification
    /// with a delivery still <c>queued</c>, <c>sending</c> or <c>retrying</c> is kept whole, so the delivery worker never
    /// loses a row it is working on (ADR 0014); a later purge deletes it once it is done.
    /// </summary>
    Task<PurgeCounts> PurgeAsync(DateTimeOffset olderThan, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <param name="Notifications">Notifications deleted.</param>
/// <param name="Deliveries">Their deliveries, deleted with them.</param>
/// <param name="AuditEntries">Audit entries deleted.</param>
/// <param name="TelegramLinks">Expired, unused Telegram link tokens deleted.</param>
/// <param name="KeptInFlight">Notifications old enough to delete but kept because a delivery is still in progress.</param>
public sealed record PurgeCounts(int Notifications, int Deliveries, int AuditEntries, int TelegramLinks, int KeptInFlight);
