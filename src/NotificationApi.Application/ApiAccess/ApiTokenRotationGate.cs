namespace NotificationApi.Application.ApiAccess;

/// <summary>
/// Lets one token rotation run at a time, from saving the new token to re-publishing it (spec §8.3 "Rotation"), so
/// two rotations in quick succession (e.g. a double-click on <strong>Rotate token</strong>) can't publish the earlier
/// token after the later one is saved. Registered as a singleton.
/// </summary>
public sealed class ApiTokenRotationGate : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>Waits for any rotation in progress; dispose the result to let the next one run.</summary>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken);
        return new Release(_semaphore);
    }

    public void Dispose() => _semaphore.Dispose();

    private sealed class Release(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
