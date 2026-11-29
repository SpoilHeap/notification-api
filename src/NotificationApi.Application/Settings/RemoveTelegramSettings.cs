using Microsoft.Extensions.Logging;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Audit;

namespace NotificationApi.Application.Settings;

/// <summary>
/// Removes the Telegram bot token (spec §6). Telegram endpoints stay; their deliveries fail with "Telegram is not
/// configured" until a token is saved again. The bot's id and username are kept, so a token for another bot later
/// still gets the "different bot" warning. The update poller stops (<see cref="TelegramBotChanges"/>). Audited (AC82).
/// </summary>
public sealed partial class RemoveTelegramSettings(
    ISettingsRepository settings,
    IUnitOfWork unitOfWork,
    AuditTrail audit,
    TelegramBotChanges changes,
    TimeProvider time,
    ILogger<RemoveTelegramSettings> logger)
{
    /// <returns>False when no token was saved.</returns>
    public async Task<bool> HandleAsync(AuditActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var row = await settings.GetAsync(cancellationToken);
        if (row is null || !row.ClearTelegram(time.GetUtcNow()))
        {
            return false;
        }

        audit.Record(actor, AuditAction.Delete, AuditEntityType.Settings, SaveTelegramSettings.EntityKey, $"Telegram: bot token removed (@{row.TelegramBotUsername})");
        await unitOfWork.SaveChangesAsync(cancellationToken);
        changes.Notify();
        LogRemoved(logger, actor.HaUserId);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "HA user '{HaUserId}' removed the Telegram bot token.")]
    private static partial void LogRemoved(ILogger logger, string haUserId);
}
