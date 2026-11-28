using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Application.Telegram;

public interface ITelegramLinkRepository
{
    Task<TelegramLinkToken?> FindAsync(TelegramLinkId id, CancellationToken cancellationToken);

    /// <summary>The link whose token hashes to <paramref name="tokenHash"/>, used or not.</summary>
    Task<TelegramLinkToken?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Unused links that <paramref name="contactId"/> has, or that expired by <paramref name="now"/> (for anyone):
    /// the ones a new link replaces or purges.
    /// </summary>
    Task<IReadOnlyList<TelegramLinkToken>> ListReplaceableAsync(ContactId contactId, DateTimeOffset now, CancellationToken cancellationToken);

    void Add(TelegramLinkToken link);

    void Remove(TelegramLinkToken link);
}
