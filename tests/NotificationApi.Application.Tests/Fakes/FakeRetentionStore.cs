using NotificationApi.Application.Retention;

namespace NotificationApi.Application.Tests.Fakes;

/// <summary>Records each purge's cut-off and answers <see cref="Answer"/>.</summary>
internal sealed class FakeRetentionStore : IRetentionStore
{
    public List<(DateTimeOffset OlderThan, DateTimeOffset Now)> Calls { get; } = [];

    public PurgeCounts Answer { get; set; } = new(0, 0, 0, 0, 0);

    public Task<PurgeCounts> PurgeAsync(DateTimeOffset olderThan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Calls.Add((olderThan, now));
        return Task.FromResult(Answer);
    }
}
