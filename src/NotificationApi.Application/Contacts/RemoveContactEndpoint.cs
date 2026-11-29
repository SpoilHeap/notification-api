using Microsoft.Extensions.Logging;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Recipients;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Contacts;

/// <summary>
/// Removes one of a contact's endpoints, and that channel from its routing (AC53). No revision change. Removing the
/// Telegram endpoint also deletes the contact's unused Telegram links (spec §6 "Unlinking"), so a link still open
/// somewhere can't link the chat again.
/// </summary>
public sealed class RemoveContactEndpoint(
    IContactRepository contacts,
    ITelegramLinkRepository links,
    IUnitOfWork unitOfWork,
    AuditTrail audit,
    ILogger<RemoveContactEndpoint> logger)
{
    /// <returns>False when the contact had no such endpoint.</returns>
    public async Task<Result<bool>> HandleAsync(AuditActor actor, string contactName, ChannelType channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var found = await contacts.FindAsync(contactName, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var contact = found.Value;
        // SMS names the masked number; a Telegram chat id is never shown (spec §6).
        var shown = channel == ChannelType.Sms ? $" {contact.EndpointFor(channel)?.MaskedAddress}" : string.Empty;
        if (!contact.RemoveEndpoint(channel))
        {
            return false;
        }

        if (channel == ChannelType.Telegram)
        {
            foreach (var link in await links.ListUnusedAsync(contact.Id, cancellationToken))
            {
                links.Remove(link);
            }
        }

        audit.Record(actor, AuditAction.Delete, AuditEntityType.Endpoint, contact.Handle.ToString(), $"{ChannelNames.Of(channel)} endpoint{shown} removed (and from routing)");
        await unitOfWork.SaveChangesAsync(cancellationToken);
        RecipientLog.EndpointRemoved(logger, actor.HaUserId, channel, contact.Handle);
        return true;
    }
}
