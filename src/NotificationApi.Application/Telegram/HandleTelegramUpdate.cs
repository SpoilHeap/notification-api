using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Recipients;
using NotificationApi.Application.Settings;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Notifications;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Application.Telegram;

/// <summary>
/// Answers one update from the poller (spec §6 "Updates the bot answers"). Only messages in private chats count;
/// everything else is ignored, not answered. <c>/start &lt;token&gt;</c> (Telegram sends the link's <c>start</c>
/// parameter that way; <c>/start@&lt;this bot&gt; &lt;token&gt;</c> works too) with a valid token links the chat to the
/// token's contact, replacing any earlier chat (AC61, AC63), and uses up the token (AC62). It is audited with the actor
/// "Telegram" and doesn't change the recipients revision, because endpoints aren't part of <c>/recipients</c> (§4.2).
/// A used token sent again from the chat it linked (an update Telegram delivers again, e.g. after a restart) is answered
/// as linked again and changes nothing. Replies are plain text. A reply that can't be sent is logged; the link stays.
/// </summary>
public sealed partial class HandleTelegramUpdate(
    IContactRepository contacts,
    ITelegramLinkRepository links,
    ITelegramBotApi telegram,
    IUnitOfWork unitOfWork,
    AuditTrail audit,
    TimeProvider time,
    ILogger<HandleTelegramUpdate> logger)
{
    /// <summary>Who links a contact in the audit log: the person pressing Start, through the bot.</summary>
    public static readonly AuditActor Actor = new("telegram", "Telegram");

    public async Task<TelegramUpdateOutcome> HandleAsync(TelegramBotCredentials bot, TelegramUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bot);
        ArgumentNullException.ThrowIfNull(update);
        if (update.Message is not { IsPrivate: true } message)
        {
            LogIgnored(logger, update.UpdateId);
            return TelegramUpdateOutcome.Ignored;
        }

        var (outcome, reply) = StartParameter(message.Text, bot.BotUsername) switch
        {
            null => (TelegramUpdateOutcome.Help, TelegramReplies.Help),
            var token => await LinkAsync(token, message.ChatId, cancellationToken),
        };

        var sent = await telegram.SendMessageAsync(bot.BotToken, new TelegramOutgoingMessage(message.ChatId, reply, Html: false), cancellationToken);
        if (sent.IsFailure)
        {
            LogReplyFailed(logger, update.UpdateId, outcome, sent.Error.Message);
        }

        return outcome;
    }

    /// <summary>
    /// The parameter of a <c>/start</c> command, or null for plain <c>/start</c>, any other text, or a
    /// <c>/start@&lt;bot&gt;</c> addressed to a bot other than <paramref name="botUsername"/> (compared ignoring case).
    /// </summary>
    public static string? StartParameter(string? text, string botUsername)
    {
        var match = text is null ? Match.Empty : StartCommand().Match(text.Trim());
        if (!match.Success
            || (match.Groups["bot"] is { Success: true } addressed && !string.Equals(addressed.Value, botUsername, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return match.Groups["parameter"].Value is { Length: > 0 } parameter ? parameter : null;
    }

    private async Task<(TelegramUpdateOutcome Outcome, string Reply)> LinkAsync(string token, long chatId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var address = chatId.ToString(CultureInfo.InvariantCulture);
        var link = TelegramLinkToken.IsWellFormed(token) ? await links.FindByHashAsync(TelegramLinkToken.HashOf(token), cancellationToken) : null;
        if (link is null)
        {
            return Refuse("unknown");
        }

        if (link.IsUsed)
        {
            // Telegram delivers an update again until a poll confirms it: after a restart, or a poll cut short by a
            // token change, the /start that linked this chat comes back. Answer it as before, and change nothing.
            var linked = await contacts.FindByIdAsync(link.ContactId, cancellationToken);
            if (linked?.EndpointFor(ChannelType.Telegram)?.Address == address)
            {
                LogRepeated(logger, linked.Handle, link.Id);
                return (TelegramUpdateOutcome.AlreadyLinked, TelegramReplies.Linked(linked.Name.Value));
            }

            return Refuse("already used");
        }

        if (link.IsExpired(now))
        {
            return Refuse("expired");
        }

        var contact = await contacts.FindByIdAsync(link.ContactId, cancellationToken);
        if (contact is null)
        {
            return Refuse("for a contact that was not found");
        }

        var previous = contact.EndpointFor(ChannelType.Telegram);
        var changed = contact.LinkTelegram(address, now);
        link.Use(now);
        var summary = previous is null ? "Telegram linked"
            : changed ? "Telegram re-linked: the previous chat was replaced"
            : "Telegram re-linked (same chat)";
        audit.Record(Actor, AuditAction.Update, AuditEntityType.Contact, contact.Handle.ToString(), summary);
        if (!await unitOfWork.TrySaveChangesAsync(cancellationToken))
        {
            // E.g. Re-link was pressed at that moment and deleted this token. Nothing was saved.
            return Refuse("gone: it was replaced or deleted meanwhile");
        }

        LogLinked(logger, contact.Handle, link.Id);
        return (TelegramUpdateOutcome.Linked, TelegramReplies.Linked(contact.Name.Value));
    }

    private (TelegramUpdateOutcome Outcome, string Reply) Refuse(string reason)
    {
        LogRefused(logger, reason);
        return (TelegramUpdateOutcome.Refused, TelegramReplies.Refused);
    }

    [GeneratedRegex(@"^/start(?:@(?<bot>[A-Za-z0-9_]{1,64}))?(?:\s+(?<parameter>.*))?$", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex StartCommand();

    [LoggerMessage(Level = LogLevel.Information, Message = "Answered a repeated Telegram /start for {Handle} (link {LinkId}): this chat is already linked; nothing changed.")]
    private static partial void LogRepeated(ILogger logger, Handle handle, TelegramLinkId linkId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Linked Telegram for {Handle} (link {LinkId}).")]
    private static partial void LogLinked(ILogger logger, Handle handle, TelegramLinkId linkId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused a Telegram link: the token is {Reason}.")]
    private static partial void LogRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignored Telegram update {UpdateId}: not a message in a private chat.")]
    private static partial void LogIgnored(ILogger logger, long updateId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't answer Telegram update {UpdateId} ({Outcome}): {Error}")]
    private static partial void LogReplyFailed(ILogger logger, long updateId, TelegramUpdateOutcome outcome, string error);
}
