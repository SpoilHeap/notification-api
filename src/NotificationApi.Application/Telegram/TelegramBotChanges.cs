namespace NotificationApi.Application.Telegram;

/// <summary>
/// Signals that the Telegram bot token was saved or removed, so the update poller restarts with it at once instead of
/// finishing its 25 s long poll with the old one (spec §6 "Poller"). A singleton.
/// </summary>
public sealed class TelegramBotChanges
{
    private TaskCompletionSource _next = NewSource();

    /// <summary>
    /// Completes at the next <see cref="Notify"/>. Take it <em>before</em> reading the token, so a change made while
    /// reading still completes it.
    /// </summary>
    public Task NextChange => Volatile.Read(ref _next).Task;

    /// <summary>Never blocks.</summary>
    public void Notify() => Interlocked.Exchange(ref _next, NewSource()).TrySetResult();

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
