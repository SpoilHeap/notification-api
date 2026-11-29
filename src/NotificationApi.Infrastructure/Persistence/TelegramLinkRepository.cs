using Microsoft.EntityFrameworkCore;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Infrastructure.Persistence;

internal sealed class TelegramLinkRepository(NotificationDbContext db) : ITelegramLinkRepository
{
    public Task<TelegramLinkToken?> FindAsync(TelegramLinkId id, CancellationToken cancellationToken) =>
        db.TelegramLinkTokens.SingleOrDefaultAsync(l => l.Id == id, cancellationToken);

    public Task<TelegramLinkToken?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken) =>
        db.TelegramLinkTokens.SingleOrDefaultAsync(l => l.TokenHash == tokenHash, cancellationToken);

    public async Task<IReadOnlyList<TelegramLinkToken>> ListReplaceableAsync(ContactId contactId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.TelegramLinkTokens
            .Where(l => l.UsedAt == null && (l.ContactId == contactId || l.ExpiresAt <= now))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<TelegramLinkToken>> ListUnusedAsync(ContactId? contactId, CancellationToken cancellationToken)
    {
        var unused = db.TelegramLinkTokens.Where(l => l.UsedAt == null);
        if (contactId is { } id)
        {
            unused = unused.Where(l => l.ContactId == id);
        }

        return await unused.ToListAsync(cancellationToken);
    }

    public void Add(TelegramLinkToken link) => db.TelegramLinkTokens.Add(link);

    public void Remove(TelegramLinkToken link) => db.TelegramLinkTokens.Remove(link);
}
