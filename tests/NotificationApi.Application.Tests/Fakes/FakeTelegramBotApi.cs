using NotificationApi.Application.Common;
using NotificationApi.Application.Telegram;

namespace NotificationApi.Application.Tests.Fakes;

/// <summary>
/// A Bot API where tokens are known in advance: <see cref="Bots"/> maps a token to its bot; any other token is
/// rejected as Telegram does (<c>401 Unauthorized</c>). Records every call.
/// </summary>
internal sealed class FakeTelegramBotApi : ITelegramBotApi
{
    public Dictionary<string, TelegramBot> Bots { get; } = [];

    public List<string> GetMeCalls { get; } = [];

    public List<(string Token, TelegramOutgoingMessage Message)> Sent { get; } = [];

    public List<(string Token, long? Offset)> GetUpdatesCalls { get; } = [];

    /// <summary>The answers to the next <c>getUpdates</c> calls, in order; then an empty list.</summary>
    public Queue<Result<IReadOnlyList<TelegramUpdate>>> Updates { get; } = new();

    /// <summary>Makes every <c>sendMessage</c> fail with this error.</summary>
    public Error? SendError { get; set; }

    /// <summary>Overrides the answer to every <c>getMe</c> (e.g. a timeout).</summary>
    public Error? GetMeError { get; set; }

    public Task<Result<TelegramBot>> GetMeAsync(string botToken, CancellationToken cancellationToken)
    {
        GetMeCalls.Add(botToken);
        if (GetMeError is not null)
        {
            return Task.FromResult<Result<TelegramBot>>(GetMeError);
        }

        return Task.FromResult<Result<TelegramBot>>(
            Bots.TryGetValue(botToken, out var bot) ? bot : TelegramApiErrors.Rejected(401, "Unauthorized"));
    }

    public Task<Result<long?>> SendMessageAsync(string botToken, TelegramOutgoingMessage message, CancellationToken cancellationToken)
    {
        Sent.Add((botToken, message));
        if (SendError is not null)
        {
            return Task.FromResult<Result<long?>>(SendError);
        }

        return Task.FromResult<Result<long?>>(Bots.ContainsKey(botToken) ? Sent.Count : TelegramApiErrors.Rejected(401, "Unauthorized"));
    }

    public Task<Result<IReadOnlyList<TelegramUpdate>>> GetUpdatesAsync(string botToken, long? offset, CancellationToken cancellationToken)
    {
        GetUpdatesCalls.Add((botToken, offset));
        return Task.FromResult(Updates.TryDequeue(out var next) ? next : Result<IReadOnlyList<TelegramUpdate>>.Success([]));
    }
}
