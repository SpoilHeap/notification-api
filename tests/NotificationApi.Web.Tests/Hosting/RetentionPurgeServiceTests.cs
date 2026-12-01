using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NotificationApi.Application.Retention;
using NotificationApi.Web.Hosting;

namespace NotificationApi.Web.Tests.Hosting;

/// <summary>
/// The retention purge's schedule (AC73): a minute after start, then every 24 h, and an hour after a failed run. It
/// runs on a fake clock inside the real app (whose own purge service is removed), with a scripted store.
/// </summary>
public sealed class RetentionPurgeServiceTests : IAsyncLifetime
{
    private readonly NotificationApiFactory _factory = new();
    private readonly ScriptedStore _store = new();
    private readonly CountingTime _time = new();
    private RetentionPurgeService? _service;

    public RetentionPurgeServiceTests()
    {
        _factory.TestServices.Add(services =>
        {
            services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(RetentionPurgeService)));
            services.RemoveAll<IRetentionStore>();
            services.AddSingleton<IRetentionStore>(_store);
        });
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task AC73_It_purges_a_minute_after_start_then_every_24_hours()
    {
        await StartAsync();
        await _time.WaitForTimersAsync(1);

        _time.Fake.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _store.Calls.ShouldBeEmpty();

        _time.Fake.Advance(TimeSpan.FromSeconds(1));
        await TestRequests.WaitUntilAsync(() => _store.Calls.Count == 1, "the first purge, a minute after start");
        await _time.WaitForTimersAsync(2);

        _time.Fake.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _store.Calls.Count.ShouldBe(1);

        _time.Fake.Advance(TimeSpan.FromSeconds(1));
        await TestRequests.WaitUntilAsync(() => _store.Calls.Count == 2, "the daily purge");

        _factory.Logs.Entries.Count(e => e.StartsWith("Information NotificationApi.Application.Retention.PurgeExpiredLogs: Retention purge", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Fact]
    public async Task A_failed_run_is_logged_and_tried_again_after_an_hour()
    {
        _store.FailNext = true;
        await StartAsync();
        await _time.WaitForTimersAsync(1);

        _time.Fake.Advance(RetentionPurgeService.StartupDelay);
        await TestRequests.WaitUntilAsync(() => _store.Calls.Count == 1, "the first purge");
        await _time.WaitForTimersAsync(2);
        _factory.Logs.Entries.ShouldContain(e => e.StartsWith("Error NotificationApi.Web.Hosting.RetentionPurgeService: The retention purge failed; trying again in 60 minutes.", StringComparison.Ordinal));

        _time.Fake.Advance(TimeSpan.FromHours(1));
        await TestRequests.WaitUntilAsync(() => _store.Calls.Count == 2, "the retry");
    }

    [Fact]
    public async Task It_stops_while_waiting()
    {
        await StartAsync();
        await _time.WaitForTimersAsync(1);

        await _service!.StopAsync(TestContext.Current.CancellationToken);

        _service.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
        _store.Calls.ShouldBeEmpty();
    }

    public async ValueTask DisposeAsync()
    {
        if (_service is not null)
        {
            await _service.StopAsync(CancellationToken.None);
            _service.Dispose();
        }

        await _factory.DisposeAsync();
    }

    private async Task StartAsync()
    {
        _ = _factory.Services; // start the app (migrations)
        _service = new RetentionPurgeService(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            _time,
            _factory.Services.GetRequiredService<ILogger<RetentionPurgeService>>());
        await _service.StartAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Records each purge (its <c>now</c> is the app's clock, not this test's); <see cref="FailNext"/> makes the next one throw.</summary>
    private sealed class ScriptedStore : IRetentionStore
    {
        private readonly List<DateTimeOffset> _calls = [];
        private readonly Lock _lock = new();

        public bool FailNext { get; set; }

        public IReadOnlyList<DateTimeOffset> Calls
        {
            get
            {
                lock (_lock)
                {
                    return [.. _calls];
                }
            }
        }

        public Task<PurgeCounts> PurgeAsync(DateTimeOffset olderThan, DateTimeOffset now, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _calls.Add(now);
            }

            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("database is locked");
            }

            return Task.FromResult(new PurgeCounts(0, 0, 0, 0, 0));
        }
    }

    /// <summary>A fake clock that counts the timers created, so a test can wait until the service is waiting.</summary>
    private sealed class CountingTime : TimeProvider
    {
        private int _timers;

        public FakeTimeProvider Fake { get; } = new(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override long TimestampFrequency => Fake.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => Fake.GetUtcNow();

        public override long GetTimestamp() => Fake.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Fake.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }

        public Task WaitForTimersAsync(int count) =>
            TestRequests.WaitUntilAsync(() => Volatile.Read(ref _timers) >= count, $"the service should be waiting ({count} timer(s))");
    }
}
