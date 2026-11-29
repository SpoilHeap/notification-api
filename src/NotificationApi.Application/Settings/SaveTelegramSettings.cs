using Microsoft.Extensions.Logging;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Settings;

namespace NotificationApi.Application.Settings;

/// <summary>
/// Saves the Telegram bot token from the Settings page (spec §6 "Bot token", AC70). The token is checked with
/// <c>getMe</c> first: one Telegram rejects is refused with Telegram's error and nothing is saved. A token for a
/// different bot than the stored one (another <c>getMe</c> id) is only saved once the admin confirms the warning,
/// because contacts linked to the old bot must link again. The token is encrypted before it is stored and is never
/// logged, audited or shown again (only masked). The change is audited (AC82). The channel reads the token at send
/// time, and <see cref="TelegramBotChanges"/> restarts the update poller, so a change applies without a restart.
/// Changing the bot deletes every unused link token (spec §6 "Changing the bot"): those links name the old bot.
/// </summary>
public sealed partial class SaveTelegramSettings(
    ISettingsRepository settings,
    ISecretProtector protector,
    ITimeLimitedProtector confirmationProtector,
    ITelegramLinkRepository links,
    ITelegramBotApi telegram,
    IUnitOfWork unitOfWork,
    AuditTrail audit,
    TelegramBotChanges changes,
    TimeProvider time,
    ILogger<SaveTelegramSettings> logger)
{
    public const string EntityKey = "telegram";

    /// <summary>The purpose the pending token of a "different bot" warning is protected for (see <see cref="ITimeLimitedProtector"/>).</summary>
    public const string PendingTokenPurpose = "Telegram.PendingBotToken";

    /// <summary>How long the admin has to confirm a "different bot" warning.</summary>
    public static readonly TimeSpan ConfirmationLifetime = TimeSpan.FromMinutes(15);

    public async Task<Result<SaveTelegramOutcome>> HandleAsync(AuditActor actor, SaveTelegramSettingsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(command);
        var errors = TelegramBotToken.Validate(command.BotToken, out var token);
        if (errors.Count > 0)
        {
            LogRejected(logger, "invalid format");
            return Error.Validation(errors);
        }

        var bot = await telegram.GetMeAsync(token, cancellationToken);
        if (bot.IsFailure)
        {
            LogRejected(logger, bot.Error.Code);
            return Error.Validation(new Dictionary<string, string[]> { [TelegramFields.BotToken] = [bot.Error.Message] });
        }

        var current = await settings.GetAsync(cancellationToken);
        var previousUsername = current?.TelegramBotUsername;
        var changesBot = current?.TelegramBotId is { } previousId && previousId != bot.Value.Id;
        if (changesBot && command.ConfirmedBotId != bot.Value.Id)
        {
            LogNeedsConfirmation(logger, previousUsername, bot.Value.Username);
            return SaveTelegramOutcome.Confirm(new TelegramBotChange(previousUsername, bot.Value.Username, bot.Value.Id, confirmationProtector.Protect(PendingTokenPurpose, token, ConfirmationLifetime)));
        }

        var now = time.GetUtcNow();
        var row = current ?? AppSettings.CreateDefault(now);
        var wasConfigured = row.TelegramConfigured;
        row.SetTelegram(protector.Protect(token), TelegramBotToken.Hint(token), bot.Value.Id, bot.Value.Username, now);
        if (current is null)
        {
            settings.Add(row);
        }

        if (changesBot)
        {
            foreach (var link in await links.ListUnusedAsync(contactId: null, cancellationToken))
            {
                links.Remove(link);
            }
        }

        var summary = changesBot
            ? $"Telegram: bot changed from @{previousUsername} to @{bot.Value.Username}; linked contacts must link again"
            : $"Telegram: bot token {(wasConfigured ? "replaced" : "set")} (@{bot.Value.Username})";
        audit.Record(actor, wasConfigured ? AuditAction.Update : AuditAction.Create, AuditEntityType.Settings, EntityKey, summary);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        changes.Notify();
        LogSaved(logger, actor.HaUserId, bot.Value.Username);
        return SaveTelegramOutcome.Done(TelegramSettingsView.From(row));
    }

    /// <summary>
    /// Saves the token a "different bot" warning carried, once the admin confirms it within
    /// <see cref="ConfirmationLifetime"/>. An expired, tampered or foreign pending token asks for the token again.
    /// </summary>
    public async Task<Result<SaveTelegramOutcome>> ConfirmAsync(AuditActor actor, ConfirmTelegramBotCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var token = string.IsNullOrEmpty(command.PendingToken) ? null : confirmationProtector.Unprotect(PendingTokenPurpose, command.PendingToken);
        if (token is not { IsSuccess: true })
        {
            LogRejected(logger, "unreadable pending token");
            return Error.Validation(new Dictionary<string, string[]> { [TelegramFields.BotToken] = ["The confirmation has expired. Enter the bot token again."] });
        }

        return await HandleAsync(actor, new SaveTelegramSettingsCommand(token.Value, command.BotId), cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "HA user '{HaUserId}' saved the Telegram bot token for @{BotUsername}.")]
    private static partial void LogSaved(ILogger logger, string haUserId, string botUsername);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rejected the Telegram bot token ({Reason}).")]
    private static partial void LogRejected(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The Telegram bot token is for @{NewUsername}, not @{PreviousUsername}; waiting for the admin to confirm the change.")]
    private static partial void LogNeedsConfirmation(ILogger logger, string? previousUsername, string newUsername);
}
