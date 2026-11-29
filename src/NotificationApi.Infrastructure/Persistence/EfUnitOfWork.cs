using Microsoft.EntityFrameworkCore;
using NotificationApi.Application.Common;

namespace NotificationApi.Infrastructure.Persistence;

internal sealed class EfUnitOfWork(NotificationDbContext db) : IUnitOfWork
{
    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);

    public async Task<bool> TrySaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // The save ran in one transaction, so nothing was written. Forget the rejected changes, or the next save
            // in this scope would try them again.
            db.ChangeTracker.Clear();
            return false;
        }
    }
}
