using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NotificationApi.Application.Retention;
using NotificationApi.Application.Tests.Fakes;
using NotificationApi.Domain.Settings;

namespace NotificationApi.Application.Tests.Retention;

/// <summary>The retention purge's use case (AC73): the cut-off it derives from the setting, and its log line.</summary>
public sealed class PurgeExpiredLogsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 3, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);
    private readonly InMemorySettings _settings = new();
    private readonly FakeRetentionStore _store = new();
    private readonly ListLogger<PurgeExpiredLogs> _log = new();

    private PurgeExpiredLogs Purge => new(_settings, _store, _time, _log);

    [Fact]
    public async Task AC73_With_no_settings_saved_it_keeps_30_days()
    {
        var result = await Purge.HandleAsync(CancellationToken.None);

        result.RetentionDays.ShouldBe(30);
        result.OlderThan.ShouldBe(Now.AddDays(-30));
        _store.Calls.ShouldBe([(Now.AddDays(-30), Now)]);
    }

    [Fact]
    public async Task AC73_It_uses_the_retention_from_the_settings_page_on_every_run()
    {
        var row = AppSettings.CreateDefault(Now);
        row.SetRetentionDays(7, Now);
        _settings.Add(row);
        await Purge.HandleAsync(CancellationToken.None);

        row.SetRetentionDays(1, Now);
        _time.Advance(TimeSpan.FromDays(1));
        await Purge.HandleAsync(CancellationToken.None);

        _store.Calls.ShouldBe([(Now.AddDays(-7), Now), (Now, Now.AddDays(1))]);
    }

    [Fact]
    public async Task It_logs_the_counts_at_information()
    {
        _store.Answer = new PurgeCounts(Notifications: 3, Deliveries: 5, AuditEntries: 7, TelegramLinks: 2, KeptInFlight: 1);

        var result = await Purge.HandleAsync(CancellationToken.None);

        result.Counts.ShouldBe(_store.Answer);
        var (level, text) = _log.Entries.ShouldHaveSingleItem();
        level.ShouldBe(LogLevel.Information);
        text.ShouldStartWith("Retention purge (30 days, before 2026-12-01 03:00:00Z): deleted 3 notification(s) with 5 delivery(ies), 7 audit entry(ies) and 2 expired Telegram link(s); kept 1 old notification(s) still being delivered.");
    }
}
