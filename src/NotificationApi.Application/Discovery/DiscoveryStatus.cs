namespace NotificationApi.Application.Discovery;

public enum DiscoveryState
{
    Pending,
    Skipped,
    Published,
    Failed,
}

/// <summary>The latest discovery outcome, shown on the Integration page (spec §9.4 fallback).</summary>
public sealed record DiscoveryStatus(DiscoveryState State, string? Uuid, string? Error, int Attempts, DateTimeOffset? At)
{
    public static readonly DiscoveryStatus Pending = new(DiscoveryState.Pending, null, null, 0, null);

    public static DiscoveryStatus Skipped(string reason, DateTimeOffset at) => new(DiscoveryState.Skipped, null, reason, 0, at);

    public static DiscoveryStatus Published(string uuid, int attempts, DateTimeOffset at) => new(DiscoveryState.Published, uuid, null, attempts, at);

    /// <summary>Still pending: an attempt failed and another is scheduled.</summary>
    public static DiscoveryStatus Retrying(string error, int attempts, DateTimeOffset at) => new(DiscoveryState.Pending, null, error, attempts, at);

    public static DiscoveryStatus Failed(string error, int attempts, DateTimeOffset at) => new(DiscoveryState.Failed, null, error, attempts, at);
}

/// <summary>
/// Holds the latest <see cref="DiscoveryStatus"/> for this process, and orders publications. Registered as a singleton.
/// </summary>
/// <remarks>
/// A token rotation publishes while the start-up publication may still be retrying with the old token. Each
/// publication takes a number from <see cref="BeginPublication"/>; only the latest one may attempt or record a status,
/// and attempts never overlap (<see cref="Attempts"/>), so the Supervisor can't end up holding the older token.
/// </remarks>
public sealed class DiscoveryStatusStore : IDisposable
{
    private volatile DiscoveryStatus _current = DiscoveryStatus.Pending;
    private long _latest;

    public DiscoveryStatus Current => _current;

    /// <summary>Held around each attempt and the status it records, so attempts reach the Supervisor in order.</summary>
    internal SemaphoreSlim Attempts { get; } = new(1, 1);

    public void Set(DiscoveryStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        _current = status;
    }

    /// <summary>Starts a publication. Every earlier one is superseded and stops before its next attempt.</summary>
    public long BeginPublication() => Interlocked.Increment(ref _latest);

    public bool IsLatest(long publication) => Interlocked.Read(ref _latest) == publication;

    public void Dispose() => Attempts.Dispose();
}
