using Microsoft.Extensions.Logging;
using NotificationApi.Application.Settings;
using NotificationApi.Domain.Settings;

namespace NotificationApi.Application.Retention;

/// <param name="RetentionDays">The retention period the purge used.</param>
/// <param name="OlderThan">Rows from before this were deleted.</param>
/// <param name="Counts">What was deleted (and kept).</param>
public sealed record PurgeResult(int RetentionDays, DateTimeOffset OlderThan, PurgeCounts Counts);

/// <summary>
/// The retention purge (spec §7, AC73), run daily by a background service: deletes notifications (with their
/// deliveries) and audit entries older than the retention period from the Settings page (AC72, 30 days by default),
/// and unused Telegram link tokens past their expiry (spec §7 "TelegramLinkToken"). A notification is "older" when it
/// was created strictly before now minus the period. Notifications with a delivery still in progress are kept until it
/// is done (see <see cref="IRetentionStore"/>). Logs the counts at Information.
/// </summary>
public sealed partial class PurgeExpiredLogs(ISettingsRepository settings, IRetentionStore store, TimeProvider time, ILogger<PurgeExpiredLogs> logger)
{
    public async Task<PurgeResult> HandleAsync(CancellationToken cancellationToken)
    {
        var days = (await settings.GetAsync(cancellationToken))?.RetentionDays ?? AppSettings.DefaultRetentionDays;
        var now = time.GetUtcNow();
        var olderThan = now - TimeSpan.FromDays(days);
        var counts = await store.PurgeAsync(olderThan, now, cancellationToken);
        LogPurged(logger, days, olderThan, counts.Notifications, counts.Deliveries, counts.AuditEntries, counts.TelegramLinks, counts.KeptInFlight);
        return new PurgeResult(days, olderThan, counts);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention purge ({RetentionDays} days, before {OlderThan:u}): deleted {Notifications} notification(s) with {Deliveries} delivery(ies), {AuditEntries} audit entry(ies) and {TelegramLinks} expired Telegram link(s); kept {KeptInFlight} old notification(s) still being delivered.")]
    private static partial void LogPurged(ILogger logger, int retentionDays, DateTimeOffset olderThan, int notifications, int deliveries, int auditEntries, int telegramLinks, int keptInFlight);
}
