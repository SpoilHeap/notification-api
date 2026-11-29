using NotificationApi.Application.Common;
using NotificationApi.Application.Contacts;
using NotificationApi.Application.Recipients;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Application.Telegram;

/// <summary>
/// Whether a link shown on the contact page has been used yet (spec §6 "Linking": the page checks every 2 s and
/// switches to <i>Linked</i>). A link that a newer one replaced, or that belongs to another contact, is not found.
/// </summary>
public sealed class GetTelegramLinkStatus(IContactRepository contacts, ITelegramLinkRepository links, TimeProvider time)
{
    public async Task<Result<TelegramLinkStatus>> HandleAsync(string contactName, TelegramLinkId linkId, CancellationToken cancellationToken)
    {
        var found = await contacts.FindAsync(contactName, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var link = await links.FindAsync(linkId, cancellationToken);
        if (link is null || link.ContactId != found.Value.Id)
        {
            return TelegramLinkErrors.NotFound;
        }

        return link.UsedAt is { } usedAt
            ? new TelegramLinkStatus(TelegramLinkState.Linked, usedAt)
            : new TelegramLinkStatus(link.IsExpired(time.GetUtcNow()) ? TelegramLinkState.Expired : TelegramLinkState.Pending, null);
    }
}
