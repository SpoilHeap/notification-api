using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Application.Tests.Fakes;

/// <summary>Telegram link tokens over a list.</summary>
internal sealed class InMemoryTelegramLinks : ITelegramLinkRepository
{
    public List<TelegramLinkToken> Links { get; } = [];

    public Task<TelegramLinkToken?> FindAsync(TelegramLinkId id, CancellationToken cancellationToken) =>
        Task.FromResult(Links.SingleOrDefault(l => l.Id == id));

    public Task<TelegramLinkToken?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken) =>
        Task.FromResult(Links.SingleOrDefault(l => l.TokenHash.AsSpan().SequenceEqual(tokenHash)));

    public Task<IReadOnlyList<TelegramLinkToken>> ListReplaceableAsync(ContactId contactId, DateTimeOffset now, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TelegramLinkToken>>([.. Links.Where(l => !l.IsUsed && (l.ContactId == contactId || l.IsExpired(now)))]);

    public Task<IReadOnlyList<TelegramLinkToken>> ListUnusedAsync(ContactId? contactId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TelegramLinkToken>>([.. Links.Where(l => !l.IsUsed && (contactId is null || l.ContactId == contactId))]);

    public void Add(TelegramLinkToken link) => Links.Add(link);

    public void Remove(TelegramLinkToken link) => Links.Remove(link);
}
