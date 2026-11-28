using System.Globalization;
using Microsoft.Extensions.Logging;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Contacts;
using NotificationApi.Application.Recipients;
using NotificationApi.Application.Settings;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Application.Telegram;

/// <summary>
/// <b>Link Telegram</b> on the contact page (spec §6 "Linking", AC60): creates a one-time link token for the contact,
/// valid for 24 h, and returns <c>https://t.me/&lt;bot&gt;?start=&lt;token&gt;</c>. Only the token's hash is stored.
/// The contact's earlier unused links are deleted, so only the newest works, and expired unused links of any contact
/// are purged. Needs a saved bot token (the link names its bot). Audited without the token (AC82).
/// </summary>
public sealed partial class CreateTelegramLink(
    IContactRepository contacts,
    ITelegramLinkRepository links,
    ISettingsRepository settings,
    IUnitOfWork unitOfWork,
    AuditTrail audit,
    TimeProvider time,
    ILogger<CreateTelegramLink> logger)
{
    public async Task<Result<TelegramLink>> HandleAsync(AuditActor actor, string contactName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var found = await contacts.FindAsync(contactName, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        if (await settings.GetAsync(cancellationToken) is not { TelegramConfigured: true, TelegramBotUsername: { } username })
        {
            return TelegramLinkErrors.BotNotConfigured;
        }

        var contact = found.Value;
        var now = time.GetUtcNow();
        foreach (var old in await links.ListReplaceableAsync(contact.Id, now, cancellationToken))
        {
            links.Remove(old);
        }

        var link = TelegramLinkToken.Issue(contact.Id, now, out var token);
        links.Add(link);
        var expires = link.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        audit.Record(actor, AuditAction.Create, AuditEntityType.TelegramLink, contact.Handle.ToString(), $"Telegram link created for @{username} (expires {expires} UTC)");
        await unitOfWork.SaveChangesAsync(cancellationToken);
        LogCreated(logger, actor.HaUserId, contact.Handle, link.Id);
        return new TelegramLink(link.Id, $"https://t.me/{username}?start={token}", link.ExpiresAt);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "HA user '{HaUserId}' created Telegram link {LinkId} for {Handle}.")]
    private static partial void LogCreated(ILogger logger, string haUserId, Handle handle, TelegramLinkId linkId);
}
