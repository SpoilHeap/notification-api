using NotificationApi.Application.Common;
using NotificationApi.Application.Telegram;

namespace NotificationApi.Web.Hosting;

/// <summary>
/// The Telegram update poller (spec §6 "Poller"): a thin loop around <see cref="PollTelegramUpdates"/>, one scope per
/// poll. It keeps the <c>getUpdates</c> offset in memory only (Telegram keeps unconfirmed updates for 24 h and sends
/// them again, and answering a <c>/start</c> again is idempotent). With no bot token saved it idles.
/// <see cref="TelegramBotChanges"/> (a token saved or removed) cuts the current long poll short and starts again with the
/// new token, keeping the offset while the bot is the same one (a new token for another bot starts with none). On an error it
/// waits <see cref="Backoff"/> (5 s, 10 s, 20 s, 40 s, then 60 s) and tries again; it logs a Warning when a run of
/// failures starts (and again if the kind of error changes), Debug for the rest of the run, and Information when it
/// recovers. A 409 Conflict gets its own explanation. It never calls <c>deleteWebhook</c>. Which bot it polls is logged
/// once its first poll for that bot answers (the poll is the token's first use).
/// </summary>
internal sealed partial class TelegramPollerService(
    IServiceScopeFactory scopes,
    TelegramBotChanges changes,
    TimeProvider time,
    ILogger<TelegramPollerService> logger) : BackgroundService
{
    /// <summary>With no token, the database is read again this often, in case a change wasn't signalled.</summary>
    public static readonly TimeSpan IdlePoll = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    private const int Conflict = 409;

    /// <summary>The wait after the <paramref name="failures"/>th failure in a row: 5 s, doubling, at most 60 s.</summary>
    public static TimeSpan Backoff(int failures)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failures, 1);
        var seconds = FirstBackoff.TotalSeconds * Math.Pow(2, Math.Min(failures - 1, 10));
        return seconds >= MaxBackoff.TotalSeconds ? MaxBackoff : TimeSpan.FromSeconds(seconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var run = new RunState();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var change = changes.NextChange; // before reading the token, so a change made meanwhile isn't missed
                var outcome = await PollAsync(run, change, stoppingToken);
                if (outcome is not var (result, exception))
                {
                    run.Restart(); // the token changed mid-poll
                    continue;
                }

                var wait = Record(run, result, exception);
                if (wait > TimeSpan.Zero && await WaitAsync(change, wait, stoppingToken))
                {
                    run.Restart();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: unconfirmed updates stay with Telegram for the next start.
        }
    }

    /// <returns>The poll's result, or null if the token changed before it finished.</returns>
    private async Task<(TelegramPollResult Result, Exception? Exception)?> PollAsync(RunState run, Task change, CancellationToken stoppingToken)
    {
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var polling = PollOnceAsync(run.Offset, run.BotId, poll.Token);
#pragma warning disable VSTHRD003 // The change signal is a TaskCompletionSource with asynchronous continuations: no deadlock.
        if (await Task.WhenAny(polling, change) == polling)
#pragma warning restore VSTHRD003
        {
            return await polling;
        }

        await poll.CancelAsync();
        try
        {
            await polling;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Cut short for the new token.
        }

        stoppingToken.ThrowIfCancellationRequested();
        return null;
    }

    private async Task<(TelegramPollResult Result, Exception? Exception)> PollOnceAsync(long? offset, long? offsetBotId, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<PollTelegramUpdates>().HandleAsync(offset, offsetBotId, cancellationToken), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // E.g. the database is briefly locked: back off and try again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return (TelegramPollResult.Failed(new Error("telegram.poll_crashed", $"unexpected {ex.GetType().Name}"), null, offset), ex);
        }
    }

    /// <summary>Updates the run and logs. Returns how long to wait before the next poll.</summary>
    private TimeSpan Record(RunState run, TelegramPollResult result, Exception? exception)
    {
        if (result.BotId is { } botId)
        {
            // The offset is for this bot (the poll drops one that was for another bot).
            run.BotId = botId;
            run.Offset = result.NextOffset;
            if (run.AnnouncedBotId != botId)
            {
                run.AnnouncedBotId = botId;
                LogPolling(logger, result.BotUsername);
            }
        }
        switch (result.Kind)
        {
            case TelegramPollKind.Idle:
                if (run.AnnouncedBotId is not null)
                {
                    LogIdle(logger);
                    run.AnnouncedBotId = null;
                }

                run.Restart();
                return IdlePoll;

            case TelegramPollKind.Polled:
                if (run.Failures > 0)
                {
                    LogRecovered(logger, run.Failures);
                }

                run.Failures = 0;
                run.LastErrorCode = null;
                return TimeSpan.Zero;

            default:
                var error = result.Error ?? new Error("telegram.unknown", "Unknown error");
                run.Failures++;
                var wait = Backoff(run.Failures);
                var seconds = (int)wait.TotalSeconds;
                if (error.Code == run.LastErrorCode)
                {
                    LogStillFailing(logger, run.Failures, error.Message, seconds, exception);
                }
                else if (TelegramApiErrors.HttpStatusOf(error) == Conflict)
                {
                    LogConflict(logger, error.Message, seconds);
                }
                else
                {
                    LogFailed(logger, error.Message, seconds, exception);
                }

                run.LastErrorCode = error.Code;
                return wait;
        }
    }

    /// <returns>True if the token changed during the wait.</returns>
    private async Task<bool> WaitAsync(Task change, TimeSpan delay, CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var elapsed = Task.Delay(delay, time, stop.Token);
#pragma warning disable VSTHRD003 // As above.
        var first = await Task.WhenAny(elapsed, change);
#pragma warning restore VSTHRD003
        await stop.CancelAsync();
        stoppingToken.ThrowIfCancellationRequested();
        return first == change;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Polling Telegram for messages to @{BotUsername}.")]
    private static partial void LogPolling(ILogger logger, string? botUsername);

    [LoggerMessage(Level = LogLevel.Information, Message = "The Telegram bot token was removed; the poller is idle until one is saved.")]
    private static partial void LogIdle(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Polling Telegram failed; trying again in {Seconds} s, backing off to 60 s (until it works again, further failures are logged at Debug): {Error}")]
    private static partial void LogFailed(ILogger logger, string error, int seconds, Exception? exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Polling Telegram failed with 409 Conflict; trying again in {Seconds} s. Telegram allows one way of getting a bot's messages at a time: another program is polling this bot with the same token, or a webhook is set for it. The add-on never removes a webhook: stop the other program, or delete the webhook (Bot API deleteWebhook), and linking works again by itself. Telegram said: {Error}")]
    private static partial void LogConflict(ILogger logger, string error, int seconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Polling Telegram failed again ({Failures} in a row); trying again in {Seconds} s: {Error}")]
    private static partial void LogStillFailing(ILogger logger, int failures, string error, int seconds, Exception? exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Polling Telegram works again after {Failures} failed attempts.")]
    private static partial void LogRecovered(ILogger logger, int failures);

    private sealed class RunState
    {
        /// <summary>The next update id to ask for (kept across <see cref="Restart"/>, for <see cref="BotId"/> only).</summary>
        public long? Offset { get; set; }

        /// <summary>The bot <see cref="Offset"/> belongs to.</summary>
        public long? BotId { get; set; }

        public int Failures { get; set; }

        public string? LastErrorCode { get; set; }

        /// <summary>The bot last logged as polled (kept across <see cref="Restart"/>, for the start and idle messages).</summary>
        public long? AnnouncedBotId { get; set; }

        /// <summary>
        /// A new token, or none: a new run of failures logs a Warning again. The offset stays: the next poll drops it if
        /// the token is now for another bot, and otherwise it keeps updates already answered from coming back.
        /// </summary>
        public void Restart()
        {
            Failures = 0;
            LastErrorCode = null;
        }
    }
}
