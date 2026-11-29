using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NotificationApi.Application.Common;
using NotificationApi.Application.Settings;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Settings;
using NotificationApi.Web.Hosting;

namespace NotificationApi.Web.Tests.Hosting;

/// <summary>
/// The update poller loop (spec §6 "Poller"): idle without a token, restart on a token change, backoff with one
/// Warning per run of failures, the 409 explanation, and a graceful stop. It runs on a stepped fake clock against a
/// scripted Bot API, inside the real app (database, use cases), whose own poller is removed.
/// </summary>
public sealed class TelegramPollerServiceTests : IAsyncLifetime
{
    private const string Token = "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    private const string NewToken = "123456789:AAFnewnewnewnewnewnewnewnewnewnewne";
    private const string OtherBotToken = "987654321:AAGzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz";

    private readonly NotificationApiFactory _factory = new();
    private readonly ScriptedTelegram _telegram;
    private readonly SteppedTime _time = new();
    private TelegramPollerService? _poller;

    public TelegramPollerServiceTests()
    {
        _telegram = new ScriptedTelegram(_time);
        _factory.Settings[$"Logging:LogLevel:{typeof(TelegramPollerService).FullName}"] = "Debug";
        _factory.TestServices.Add(services =>
        {
            services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(TelegramPollerService)));
            services.RemoveAll<ITelegramBotApi>();
            services.AddSingleton<ITelegramBotApi>(_telegram);
        });
    }

    private TelegramBotChanges Changes => _factory.Services.GetRequiredService<TelegramBotChanges>();

    private IEnumerable<string> PollerLogs(string level) =>
        _factory.Logs.Entries.Where(e => e.StartsWith($"{level} {typeof(TelegramPollerService).FullName}:", StringComparison.Ordinal));

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void The_backoff_is_5_10_20_40_then_60_seconds() =>
        Enumerable.Range(1, 8).Select(n => (int)TelegramPollerService.Backoff(n).TotalSeconds).ShouldBe([5, 10, 20, 40, 60, 60, 60, 60]);

    [Fact]
    public async Task Without_a_token_it_idles_and_starts_polling_as_soon_as_one_is_saved()
    {
        _telegram.Script = AnswerOnceThenHang();
        await StartAsync();
        await _time.WaitForTimersAsync(1); // the idle wait
        _time.Fake.Advance(TelegramPollerService.IdlePoll);
        await _time.WaitForTimersAsync(2); // read the database again: still nothing
        _telegram.Calls.ShouldBeEmpty();

        await SaveTokenAsync(Token);

        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 2, "it polls at once, without waiting for the idle timer");
        _telegram.Calls[0].ShouldBe(new PollCall(Token, null, _time.GetUtcNow()));
        PollerLogs("Information").ShouldContain(e => e.Contains("Polling Telegram for messages to @home_alerts_bot.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_errors_it_backs_off_to_60_s_and_logs_one_warning_per_run_of_failures()
    {
        _telegram.Script = _ => Task.FromResult<Result<IReadOnlyList<TelegramUpdate>>>(TelegramApiErrors.Rejected(502, "Bad Gateway"));
        await SaveTokenAsync(Token);
        await StartAsync();
        int[] waits = [5, 10, 20, 40, 60, 60];

        for (var i = 0; i < waits.Length; i++)
        {
            await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == i + 1, $"call {i + 1}");
            await _time.WaitForTimersAsync(i + 1);
            _time.Fake.Advance(TimeSpan.FromSeconds(waits[i]) - TimeSpan.FromMilliseconds(1));
            await Task.Delay(30, TestContext.Current.CancellationToken);
            _telegram.Calls.Count.ShouldBe(i + 1, $"not before {waits[i]} s");
            _time.Fake.Advance(TimeSpan.FromMilliseconds(1));
        }

        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == waits.Length + 1, "the last call");
        var start = _telegram.Calls[0].At;
        _telegram.Calls.Select(c => (int)(c.At - start).TotalSeconds).ShouldBe([0, 5, 15, 35, 75, 135, 195]);
        PollerLogs("Warning").ShouldHaveSingleItem().ShouldContain("trying again in 5 s, backing off to 60 s (until it works again, further failures are logged at Debug): Telegram answered HTTP 502: Bad Gateway");
        PollerLogs("Debug").Count().ShouldBeGreaterThanOrEqualTo(5);
    }

    [Fact]
    public async Task It_logs_when_it_works_again_and_a_new_run_of_failures_warns_again()
    {
        var answers = new Queue<Result<IReadOnlyList<TelegramUpdate>>>(
        [
            TelegramApiErrors.Timeout,
            TelegramApiErrors.Timeout,
            Result<IReadOnlyList<TelegramUpdate>>.Success([]),
            TelegramApiErrors.Unreachable("Connection refused"),
        ]);
        _telegram.Script = ct => answers.TryDequeue(out var next) ? Task.FromResult(next) : HangAsync(ct);
        await SaveTokenAsync(Token);
        await StartAsync();

        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 1, "first");
        await _time.WaitForTimersAsync(1);
        _time.Fake.Advance(TimeSpan.FromSeconds(5));
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 2, "second");
        await _time.WaitForTimersAsync(2);
        _time.Fake.Advance(TimeSpan.FromSeconds(10));
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 4, "works, then fails again at once");
        await _time.WaitForTimersAsync(3);
        _time.Fake.Advance(TimeSpan.FromSeconds(5)); // a new run starts at 5 s again
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 5, "fifth");

        PollerLogs("Information").ShouldContain(e => e.Contains("Polling Telegram works again after 2 failed attempts.", StringComparison.Ordinal));
        PollerLogs("Warning").Select(e => e.Contains("Telegram did not answer in time.", StringComparison.Ordinal) ? "timeout" : e.Contains("Telegram is unreachable", StringComparison.Ordinal) ? "unreachable" : e)
            .ShouldBe(["timeout", "unreachable"]);
    }

    [Fact]
    public async Task A_409_conflict_is_explained_and_the_poller_never_deletes_the_webhook()
    {
        _telegram.Script = _ => Task.FromResult<Result<IReadOnlyList<TelegramUpdate>>>(
            TelegramApiErrors.Rejected(409, "Conflict: can't use getUpdates method while webhook is active; use deleteWebhook to delete the webhook first"));
        await SaveTokenAsync(Token);
        await StartAsync();

        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 1, "first");
        await _time.WaitForTimersAsync(1);
        _time.Fake.Advance(TimeSpan.FromSeconds(5));
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 2, "second");

        var warning = PollerLogs("Warning").ShouldHaveSingleItem();
        warning.ShouldContain("409 Conflict");
        warning.ShouldContain("another program is polling this bot with the same token, or a webhook is set for it");
        warning.ShouldContain("The add-on never removes a webhook");
        _telegram.OtherCalls.ShouldBeEmpty(); // only getUpdates: no deleteWebhook (the port doesn't even have it)
    }

    [Fact]
    public async Task A_token_change_cuts_the_long_poll_short_and_polls_again_with_the_new_token_keeping_the_offset_for_the_same_bot()
    {
        // Keeping the offset keeps already answered updates from coming back (Telegram redelivers unconfirmed ones).
        _telegram.Script = AnswerOnceWithUpdate41ThenHang();
        await SaveTokenAsync(Token);
        await StartAsync();
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 2, "the second poll hangs, as a long poll does");
        _telegram.Calls[1].Offset.ShouldBe(42);

        await SaveTokenAsync(NewToken); // a new token for the same bot (e.g. after /revoke)

        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 3, "it restarts at once");
        _telegram.Calls[2].ShouldBe(new PollCall(NewToken, 42, _time.GetUtcNow()));
        _telegram.Cancelled.ShouldBe(1, "the old long poll was cancelled");
        PollerLogs("Warning").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_token_for_another_bot_starts_from_no_offset()
    {
        _telegram.Script = AnswerOnceWithUpdate41ThenHang();
        await SaveTokenAsync(Token);
        await StartAsync();
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 2, "polling from 42");

        await SaveTokenAsync(OtherBotToken, botId: 987654321);

        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 3, "it restarts at once");
        _telegram.Calls[2].ShouldBe(new PollCall(OtherBotToken, null, _time.GetUtcNow()), "the offset counted the old bot's updates");
    }

    [Fact]
    public async Task Removing_and_saving_a_token_for_the_same_bot_keeps_the_offset()
    {
        _telegram.Script = AnswerOnceWithUpdate41ThenHang();
        await SaveTokenAsync(Token);
        await StartAsync();
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 2, "polling from 42");
        await RemoveTokenAsync();
        await TestRequests.WaitUntilAsync(() => _telegram.Cancelled == 1, "the poll is cut short");
        await _time.WaitForTimersAsync(1); // idle

        await SaveTokenAsync(Token);

        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 3, "polling again");
        _telegram.Calls[2].ShouldBe(new PollCall(Token, 42, _time.GetUtcNow()));
    }

    [Fact]
    public async Task Removing_the_token_stops_polling()
    {
        _telegram.Script = AnswerOnceThenHang();
        await SaveTokenAsync(Token);
        await StartAsync();
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 2, "polling");

        await RemoveTokenAsync();

        await TestRequests.WaitUntilAsync(() => _telegram.Cancelled == 1, "the poll is cut short");
        await _time.WaitForTimersAsync(1); // idle
        _time.Fake.Advance(TelegramPollerService.IdlePoll * 3);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _telegram.Calls.Count.ShouldBe(2);
        PollerLogs("Information").ShouldContain(e => e.Contains("the poller is idle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_change_during_the_backoff_retries_at_once()
    {
        _telegram.Script = _ => Task.FromResult<Result<IReadOnlyList<TelegramUpdate>>>(TelegramApiErrors.Rejected(401, "Unauthorized"));
        await SaveTokenAsync(Token);
        await StartAsync();
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 1, "first");
        await _time.WaitForTimersAsync(1);

        await SaveTokenAsync(NewToken);

        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 2, "no 5 s wait");
        _telegram.Calls[1].Token.ShouldBe(NewToken);
        PollerLogs("Warning").Count().ShouldBe(2, "a new token starts a new run of failures");
    }

    [Fact]
    public async Task Stopping_cancels_the_long_poll_and_finishes_promptly()
    {
        _telegram.Script = HangAsync;
        await SaveTokenAsync(Token);
        await StartAsync();
        await TestRequests.WaitUntilAsync(() => _telegram.Calls.Count == 1, "polling");

        await _poller!.StopAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        _telegram.Cancelled.ShouldBe(1);
        _poller.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
    }

    public async ValueTask DisposeAsync()
    {
        if (_poller is not null)
        {
            await _poller.StopAsync(CancellationToken.None);
            _poller.Dispose();
        }

        await _factory.DisposeAsync();
    }

    private static async Task<Result<IReadOnlyList<TelegramUpdate>>> HangAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }

    /// <summary>The first poll answers with update 41 ("hi", answered with the help reply); later ones hang until cancelled.</summary>
    private static Func<CancellationToken, Task<Result<IReadOnlyList<TelegramUpdate>>>> AnswerOnceWithUpdate41ThenHang()
    {
        var answered = 0;
        return ct => Interlocked.Exchange(ref answered, 1) == 0
            ? Task.FromResult(Result<IReadOnlyList<TelegramUpdate>>.Success([new TelegramUpdate(41, new TelegramIncomingMessage(1, "private", "hi"))]))
            : HangAsync(ct);
    }

    /// <summary>The first poll answers with no updates (as a long poll that timed out); later ones hang until cancelled.</summary>
    private static Func<CancellationToken, Task<Result<IReadOnlyList<TelegramUpdate>>>> AnswerOnceThenHang()
    {
        var answered = 0;
        return ct => Interlocked.Exchange(ref answered, 1) == 0 ? Task.FromResult(Result<IReadOnlyList<TelegramUpdate>>.Success([])) : HangAsync(ct);
    }

    private async Task StartAsync()
    {
        _ = _factory.Services; // start the app (migrations)
        _poller = new TelegramPollerService(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Changes,
            _time,
            _factory.Services.GetRequiredService<ILogger<TelegramPollerService>>());
        await _poller.StartAsync(TestContext.Current.CancellationToken);
    }

    private async Task SaveTokenAsync(string token, long botId = 123456789)
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();
            var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
            var row = await settings.GetAsync(CancellationToken.None);
            if (row is null)
            {
                row = AppSettings.CreateDefault(DateTimeOffset.UtcNow);
                settings.Add(row);
            }

            row.SetTelegram(protector.Protect(token), null, botId, botId == 123456789 ? "home_alerts_bot" : "other_bot", DateTimeOffset.UtcNow);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
        }

        Changes.Notify();
    }

    private async Task RemoveTokenAsync()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<ISettingsRepository>().GetAsync(CancellationToken.None))!.ClearTelegram(DateTimeOffset.UtcNow);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
        }

        Changes.Notify();
    }

    private sealed record PollCall(string Token, long? Offset, DateTimeOffset At);

    /// <summary>A Bot API whose getUpdates answers come from <see cref="Script"/>; replies always succeed.</summary>
    private sealed class ScriptedTelegram(TimeProvider time) : ITelegramBotApi
    {
        private readonly ConcurrentQueue<PollCall> _calls = new();
        private int _cancelled;

        public Func<CancellationToken, Task<Result<IReadOnlyList<TelegramUpdate>>>> Script { get; set; } =
            _ => Task.FromResult(Result<IReadOnlyList<TelegramUpdate>>.Success([]));

        public IReadOnlyList<PollCall> Calls => [.. _calls];

        public int Cancelled => Volatile.Read(ref _cancelled);

        public ConcurrentQueue<string> OtherCalls { get; } = new();

        public async Task<Result<IReadOnlyList<TelegramUpdate>>> GetUpdatesAsync(string botToken, long? offset, CancellationToken cancellationToken)
        {
            _calls.Enqueue(new PollCall(botToken, offset, time.GetUtcNow()));
            try
            {
                return await Script(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelled);
                throw;
            }
        }

        public Task<Result<TelegramBot>> GetMeAsync(string botToken, CancellationToken cancellationToken)
        {
            OtherCalls.Enqueue("getMe");
            return Task.FromResult<Result<TelegramBot>>(new TelegramBot(123456789, "home_alerts_bot"));
        }

        public Task<Result<long?>> SendMessageAsync(string botToken, TelegramOutgoingMessage message, CancellationToken cancellationToken) =>
            Task.FromResult<Result<long?>>(1L);
    }

    /// <summary>A fake clock that counts the timers created on it, so a test advances it only once the poller is waiting.</summary>
    private sealed class SteppedTime : TimeProvider
    {
        private int _timers;

        public FakeTimeProvider Fake { get; } = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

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
            TestRequests.WaitUntilAsync(() => Volatile.Read(ref _timers) >= count, $"the poller should be waiting ({count} timer(s))");
    }
}
