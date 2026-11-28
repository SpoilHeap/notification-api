using NotificationApi.Application.Common;

namespace NotificationApi.Application.Telegram;

/// <summary>
/// Port for the Telegram Bot API (spec §6, core.telegram.org/bots/api), implemented in Infrastructure. Each call is
/// one HTTP request with the bot token in its URL, so implementations never log URLs and never put the token in an
/// error (AC74). Expected failures are a <see cref="Result{T}"/> with an <see cref="TelegramApiErrors"/> error whose
/// message is ready to store or show, e.g. <c>Telegram answered HTTP 401: Unauthorized</c>. Cancellation by the
/// caller throws <see cref="OperationCanceledException"/>.
/// </summary>
public interface ITelegramBotApi
{
    /// <summary><c>getMe</c>: checks the token and says which bot it belongs to.</summary>
    Task<Result<TelegramBot>> GetMeAsync(string botToken, CancellationToken cancellationToken);

    /// <summary><c>sendMessage</c>, link previews off. Returns Telegram's <c>message_id</c> (null if it gave none).</summary>
    Task<Result<long?>> SendMessageAsync(string botToken, TelegramOutgoingMessage message, CancellationToken cancellationToken);
}

/// <summary>A bot, from <c>getMe</c>.</summary>
/// <param name="Id">The bot's user id. A different id means a different bot (spec §6 "Changing the bot").</param>
/// <param name="Username">Without the <c>@</c>, as used in <c>t.me/&lt;username&gt;</c>.</param>
public sealed record TelegramBot(long Id, string Username);

/// <param name="ChatId">The chat to send to (a linked contact's endpoint address).</param>
/// <param name="Text">The text, at most 4096 characters after parsing. Never logged.</param>
/// <param name="Html">True for <c>parse_mode=HTML</c> (notifications); false for plain text (bot replies).</param>
public sealed record TelegramOutgoingMessage(long ChatId, string Text, bool Html)
{
    public override string ToString() => $"TelegramOutgoingMessage {{ {Text.Length} characters, chat redacted, Html = {Html} }}";
}

/// <summary>The errors <see cref="ITelegramBotApi"/> returns.</summary>
public static class TelegramApiErrors
{
    private const string HttpCodePrefix = "telegram.http_";

    public static readonly Error Timeout = new("telegram.timeout", "Telegram did not answer in time.");

    /// <summary>Telegram answered with an error status or <c>"ok": false</c>.</summary>
    public static Error Rejected(int httpStatus, string description) =>
        new(HttpCodePrefix + httpStatus.ToString(System.Globalization.CultureInfo.InvariantCulture), $"Telegram answered HTTP {httpStatus}: {description}");

    /// <summary>A connection error. <paramref name="reason"/> must not contain the token.</summary>
    public static Error Unreachable(string reason) => new("telegram.unreachable", $"Telegram is unreachable: {reason}");

    /// <summary>A 2xx whose body isn't the expected JSON.</summary>
    public static Error InvalidAnswer(int httpStatus, string detail) =>
        new("telegram.invalid_answer", $"Telegram answered HTTP {httpStatus} with an unexpected body ({detail}).");

    /// <summary>The HTTP status of a <see cref="Rejected"/> error (e.g. 409 for a conflicting poller), otherwise null.</summary>
    public static int? HttpStatusOf(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Code.StartsWith(HttpCodePrefix, StringComparison.Ordinal)
            && int.TryParse(error.Code.AsSpan(HttpCodePrefix.Length), System.Globalization.CultureInfo.InvariantCulture, out var status)
            ? status
            : null;
    }
}
