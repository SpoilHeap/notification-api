using System.Text;

namespace NotificationApi.Domain.Notifications;

/// <summary>
/// Renders a title and message for one channel (spec §5 "Formatting"). Telegram gets HTML: <c>&lt;b&gt;title&lt;/b&gt;</c>,
/// a newline, then the message, with both HTML-escaped so user text can't inject markup (AC24), cut to Telegram's
/// limit (spec §6 "Long messages"). SMS gets plain text: <c>title: message</c> (AC25), never cut (SMS.to splits it).
/// With no title, just the (escaped, for Telegram) message.
/// </summary>
public static class MessageFormatter
{
    /// <summary>Telegram's limit for a message, counted after HTML parsing (so <c>&amp;lt;</c> is one character).</summary>
    public const int TelegramMaxLength = 4096;

    /// <summary>Ends a cut Telegram message. One UTF-16 code unit.</summary>
    public const char Ellipsis = '…';

    public static string Render(ChannelType channel, string? title, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return channel switch
        {
            ChannelType.Telegram => Telegram(title, message),
            ChannelType.Sms => Sms(title, message),
            _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "Unknown channel."),
        };
    }

    /// <summary>
    /// Telegram <c>parse_mode=HTML</c>. Only <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c> (and quotes) need escaping there.
    /// Telegram counts the text after parsing, in UTF-16 code units: the tags count nothing and each escape counts one.
    /// When that exceeds <see cref="TelegramMaxLength"/>, the message is cut (before escaping, so never inside an
    /// escape) to make the text exactly that long with a trailing <see cref="Ellipsis"/>; one shorter when the cut would
    /// split a surrogate pair. A title too long to leave room for any message (only possible past the API's own
    /// limits) is kept alone, the message dropped, and is itself cut the same way if it doesn't fit either.
    /// </summary>
    public static string Telegram(string? title, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrEmpty(title))
        {
            return Escape(Fit(message, TelegramMaxLength));
        }

        var messageBudget = TelegramMaxLength - title.Length - 1; // the newline counts
        return messageBudget < 0 || (messageBudget == 0 && message.Length > 0)
            ? $"<b>{Escape(Fit(title, TelegramMaxLength))}</b>"
            : $"<b>{Escape(title)}</b>\n{Escape(Fit(message, messageBudget))}";
    }

    public static string Sms(string? title, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return string.IsNullOrEmpty(title) ? message : $"{title}: {message}";
    }

    /// <summary><paramref name="text"/> if it fits in <paramref name="budget"/>, otherwise <see cref="Cut"/>.</summary>
    private static string Fit(string text, int budget) => text.Length <= budget ? text : Cut(text, budget);

    /// <summary>The start of <paramref name="text"/> and an ellipsis, together at most <paramref name="budget"/> long.</summary>
    private static string Cut(string text, int budget)
    {
        var end = Math.Min(budget - 1, text.Length); // room for the ellipsis
        if (end > 0 && end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
        {
            end--; // never split a surrogate pair
        }

        return string.Concat(text.AsSpan(0, end), [Ellipsis]);
    }

    private static string Escape(string text)
    {
        var builder = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            _ = c switch
            {
                '&' => builder.Append("&amp;"),
                '<' => builder.Append("&lt;"),
                '>' => builder.Append("&gt;"),
                '"' => builder.Append("&quot;"),
                '\'' => builder.Append("&#39;"),
                _ => builder.Append(c),
            };
        }

        return builder.ToString();
    }
}
