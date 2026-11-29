namespace NotificationApi.Application.Common;

/// <summary>Commits the changes made through repositories in the current scope.</summary>
public interface IUnitOfWork
{
    Task SaveChangesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Commits like <see cref="SaveChangesAsync"/>, but returns false instead of throwing when a row being updated or
    /// deleted was changed or deleted by someone else since it was read. Nothing is saved then, and this scope's
    /// pending changes are discarded, so the scope can carry on with a clean slate (re-reading what it needs).
    /// </summary>
    Task<bool> TrySaveChangesAsync(CancellationToken cancellationToken);
}
