using Microsoft.Extensions.Logging;
using NotificationApi.Application.Common;
using NotificationApi.Application.Settings;

namespace NotificationApi.Application.Telegram;

/// <summary>
/// One long poll of the update poller (spec §6 "Poller"): reads the bot token, asks <c>getUpdates</c> for the updates
/// from <c>offset</c>, and answers each with <see cref="HandleTelegramUpdate"/>, in order. The poller loop (Web) owns the
/// offset, the backoff and the restart on a token change. An offset belongs to the bot whose updates it counts, so it is
/// used only while the saved token is still for that bot (a new token for the same bot keeps it). Scoped: use a new
/// scope per poll.
/// </summary>
public sealed partial class PollTelegramUpdates(
    ReadTelegramBotToken readToken,
    ITelegramBotApi telegram,
    HandleTelegramUpdate handle,
    ILogger<PollTelegramUpdates> logger)
{
    /// <param name="offset">The next update id to ask for, from the last poll.</param>
    /// <param name="offsetBotId">The bot <paramref name="offset"/> was for; for another bot it is dropped.</param>
    /// <param name="cancellationToken">Cancels the poll.</param>
    public async Task<TelegramPollResult> HandleAsync(long? offset, long? offsetBotId, CancellationToken cancellationToken)
    {
        var bot = await readToken.HandleAsync(cancellationToken);
        if (bot.IsFailure)
        {
            return bot.Error == TelegramErrors.NotConfigured ? TelegramPollResult.Idle : TelegramPollResult.Failed(bot.Error, null, offset);
        }

        if (offsetBotId != bot.Value.BotId)
        {
            offset = null; // another bot's update ids
        }

        var updates = await telegram.GetUpdatesAsync(bot.Value.BotToken, offset, cancellationToken);
        if (updates.IsFailure)
        {
            return TelegramPollResult.Failed(updates.Error, bot.Value, offset);
        }

        var next = offset;
        foreach (var update in updates.Value.OrderBy(u => u.UpdateId))
        {
            try
            {
                await handle.HandleAsync(bot.Value, update, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // One bad update must not stop the bot: it is skipped, and the scope (with its DbContext) is dropped.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogUpdateFailed(logger, update.UpdateId, ex);
                return TelegramPollResult.Failed(TelegramPollErrors.UpdateFailed(update.UpdateId), bot.Value, update.UpdateId + 1);
            }

            next = update.UpdateId + 1;
        }

        return TelegramPollResult.Polled(bot.Value, next, updates.Value.Count);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Answering Telegram update {UpdateId} failed; it is skipped. Whoever sent it can try the link again.")]
    private static partial void LogUpdateFailed(ILogger logger, long updateId, Exception exception);
}

public enum TelegramPollKind
{
    /// <summary>No bot token is saved: nothing to poll.</summary>
    Idle,

    /// <summary>The poll worked (with or without updates).</summary>
    Polled,

    /// <summary>The token couldn't be read, Telegram failed, or an update couldn't be answered.</summary>
    Failed,
}

/// <param name="Kind">What happened.</param>
/// <param name="BotUsername">The bot polled, when the token could be read.</param>
/// <param name="BotId">Its id: a different id means the offset no longer applies.</param>
/// <param name="NextOffset">
/// The offset for the next poll (unchanged when nothing was confirmed), for <paramref name="BotId"/>; with no bot, the
/// offset it was given.
/// </param>
/// <param name="Updates">How many updates the poll returned.</param>
/// <param name="Error">Why it failed.</param>
public sealed record TelegramPollResult(TelegramPollKind Kind, string? BotUsername, long? BotId, long? NextOffset, int Updates, Error? Error)
{
    public static readonly TelegramPollResult Idle = new(TelegramPollKind.Idle, null, null, null, 0, null);

    public static TelegramPollResult Polled(TelegramBotCredentials bot, long? nextOffset, int updates)
    {
        ArgumentNullException.ThrowIfNull(bot);
        return new(TelegramPollKind.Polled, bot.BotUsername, bot.BotId, nextOffset, updates, null);
    }

    public static TelegramPollResult Failed(Error error, TelegramBotCredentials? bot, long? nextOffset) =>
        new(TelegramPollKind.Failed, bot?.BotUsername, bot?.BotId, nextOffset, 0, error);
}

public static class TelegramPollErrors
{
    public static Error UpdateFailed(long updateId) => new("telegram.update_failed", $"Answering update {updateId} failed (see the error above).");
}
