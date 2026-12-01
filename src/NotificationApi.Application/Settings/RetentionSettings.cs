using System.Globalization;
using Microsoft.Extensions.Logging;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Settings;

namespace NotificationApi.Application.Settings;

/// <summary>What the Settings page shows for retention (AC72).</summary>
/// <param name="Days">How many days notifications, deliveries and audit entries are kept.</param>
public sealed record RetentionSettingsView(int Days)
{
    public static RetentionSettingsView From(AppSettings? settings) => new(settings?.RetentionDays ?? AppSettings.DefaultRetentionDays);
}

public static class RetentionFields
{
    public const string Days = "retention_days";
}

/// <summary>The retention section of the Settings page.</summary>
public sealed class GetRetentionSettings(ISettingsRepository settings)
{
    public async Task<RetentionSettingsView> HandleAsync(CancellationToken cancellationToken) =>
        RetentionSettingsView.From(await settings.GetAsync(cancellationToken));
}

/// <summary>
/// Saves the retention period from the Settings page (AC72): a whole number of days from
/// <see cref="AppSettings.MinRetentionDays"/> to <see cref="AppSettings.MaxRetentionDays"/>, refused with a field error
/// otherwise. A change is audited (AC82, entity type <c>Settings</c>, key <c>retention</c>); saving the same value
/// writes nothing. The daily purge reads it each time it runs, so the change applies from its next run (AC73).
/// </summary>
public sealed partial class SaveRetentionSettings(
    ISettingsRepository settings,
    IUnitOfWork unitOfWork,
    AuditTrail audit,
    TimeProvider time,
    ILogger<SaveRetentionSettings> logger)
{
    public const string EntityKey = "retention";

    /// <param name="actor">The HA user saving, from the Ingress identity headers.</param>
    /// <param name="days">The days as typed on the page.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    public async Task<Result<RetentionSettingsView>> HandleAsync(AuditActor actor, string? days, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!int.TryParse(days?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value is < AppSettings.MinRetentionDays or > AppSettings.MaxRetentionDays)
        {
            LogRejected(logger);
            return Error.Validation(new Dictionary<string, string[]>
            {
                [RetentionFields.Days] = [$"Enter a whole number of days from {AppSettings.MinRetentionDays} to {AppSettings.MaxRetentionDays}."],
            });
        }

        var current = await settings.GetAsync(cancellationToken);
        var now = time.GetUtcNow();
        var row = current ?? AppSettings.CreateDefault(now);
        var previous = row.RetentionDays;
        if (!row.SetRetentionDays(value, now))
        {
            return RetentionSettingsView.From(row);
        }

        if (current is null)
        {
            settings.Add(row);
        }

        audit.Record(actor, AuditAction.Update, AuditEntityType.Settings, EntityKey, $"Retention changed from {Days(previous)} to {Days(value)}");
        await unitOfWork.SaveChangesAsync(cancellationToken);
        LogSaved(logger, actor.HaUserId, previous, value);
        return RetentionSettingsView.From(row);
    }

    private static string Days(int days) => days == 1 ? "1 day" : $"{days} days";

    [LoggerMessage(Level = LogLevel.Information, Message = "HA user '{HaUserId}' changed the retention from {Previous} to {Days} days.")]
    private static partial void LogSaved(ILogger logger, string haUserId, int previous, int days);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rejected the retention setting: not a whole number of days from 1 to 365.")]
    private static partial void LogRejected(ILogger logger);
}
