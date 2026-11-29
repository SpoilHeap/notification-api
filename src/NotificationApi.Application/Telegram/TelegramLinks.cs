using NotificationApi.Application.Common;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Application.Telegram;

/// <summary>A link just created, for the contact page. Shown once: the token in <see cref="Url"/> isn't stored.</summary>
/// <param name="Id">For polling the link's status.</param>
/// <param name="Url"><c>https://t.me/&lt;bot&gt;?start=&lt;token&gt;</c>. Never logged.</param>
/// <param name="ExpiresAt">24 h after it was created.</param>
public sealed record TelegramLink(TelegramLinkId Id, string Url, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"TelegramLink {{ Id = {Id}, Url = (redacted), ExpiresAt = {ExpiresAt:u} }}";
}

public enum TelegramLinkState
{
    /// <summary>Waiting for the person to press Start.</summary>
    Pending,

    /// <summary>Used: the contact's Telegram endpoint is verified.</summary>
    Linked,

    /// <summary>Not used within 24 h.</summary>
    Expired,
}

/// <param name="State">Where the link is.</param>
/// <param name="LinkedAt">When it was used, for <see cref="TelegramLinkState.Linked"/>.</param>
public sealed record TelegramLinkStatus(TelegramLinkState State, DateTimeOffset? LinkedAt);

/// <summary>What the bot answered an update with (for logs and tests).</summary>
public enum TelegramUpdateOutcome
{
    /// <summary>Not a message in a private chat: not answered.</summary>
    Ignored,

    /// <summary>A valid <c>/start &lt;token&gt;</c>: the contact is linked.</summary>
    Linked,

    /// <summary>
    /// The <c>/start &lt;token&gt;</c> that linked this chat, sent again (Telegram redelivers unconfirmed updates):
    /// answered as linked, nothing changes.
    /// </summary>
    AlreadyLinked,

    /// <summary>A <c>/start &lt;token&gt;</c> with an unknown, used or expired token (AC62).</summary>
    Refused,

    /// <summary>Plain <c>/start</c> or any other message.</summary>
    Help,
}

public static class TelegramLinkErrors
{
    public const string NotFoundCode = "telegram_link.not_found";

    public static readonly Error BotNotConfigured = new("telegram_link.bot_not_configured", "Set the Telegram bot token on Settings first.");

    public static readonly Error NotFound = new(NotFoundCode, "There is no such Telegram link for this contact (a newer link replaces it).");
}

/// <summary>The bot's replies (spec §6 "Updates the bot answers"): plain text, in English.</summary>
public static class TelegramReplies
{
    public const string Refused = "This link has expired or was already used. Ask for a new one.";

    public const string Help = "This bot sends notifications from Home Assistant. To receive them, open the link you were given.";

    public static string Linked(string displayName) => $"You're linked as {displayName}. Notifications from Home Assistant will arrive here.";
}
