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
/// parameter that way; <c>/start@bot &lt;token&gt;</c> works too) with a valid token links the chat to the token's
/// contact, replacing any earlier chat (AC61, AC63), and uses up the token (AC62). It is audited with the actor
/// "Telegram" and doesn't change the recipients revision, because endpoints aren't part of <c>/recipients</c> (§4.2).
/// Replies are plain text. A reply that can't be sent is logged; the link stays.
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

        var (outcome, reply) = StartParameter(message.Text) switch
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

    /// <summary>The parameter of a <c>/start</c> command, or null for plain <c>/start</c> or any other text.</summary>
    public static string? StartParameter(string? text)
    {
        var match = text is null ? Match.Empty : StartCommand().Match(text.Trim());
        return match.Success && match.Groups["parameter"].Value is { Length: > 0 } parameter ? parameter : null;
    }

    private async Task<(TelegramUpdateOutcome Outcome, string Reply)> LinkAsync(string token, long chatId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var link = TelegramLinkToken.IsWellFormed(token) ? await links.FindByHashAsync(TelegramLinkToken.HashOf(token), cancellationToken) : null;
        var contact = link is not null && link.IsUsable(now) ? await contacts.FindByIdAsync(link.ContactId, cancellationToken) : null;
        if (link is null || contact is null)
        {
            LogRefused(logger, link is null ? "unknown" : link.IsUsed ? "already used" : "expired");
            return (TelegramUpdateOutcome.Refused, TelegramReplies.Refused);
        }

        var previous = contact.EndpointFor(ChannelType.Telegram);
        var changed = contact.LinkTelegram(chatId.ToString(CultureInfo.InvariantCulture), now);
        link.Use(now);
        var summary = previous is null ? "Telegram linked"
            : changed ? "Telegram re-linked: the previous chat was replaced"
            : "Telegram re-linked (same chat)";
        audit.Record(Actor, AuditAction.Update, AuditEntityType.Contact, contact.Handle.ToString(), summary);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        LogLinked(logger, contact.Handle, link.Id);
        return (TelegramUpdateOutcome.Linked, TelegramReplies.Linked(contact.Name.Value));
    }

    [GeneratedRegex(@"^/start(?:@[A-Za-z0-9_]{1,64})?(?:\s+(?<parameter>.*))?$", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex StartCommand();

    [LoggerMessage(Level = LogLevel.Information, Message = "Linked Telegram for {Handle} (link {LinkId}).")]
    private static partial void LogLinked(ILogger logger, Handle handle, TelegramLinkId linkId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused a Telegram link: the token is {Reason}.")]
    private static partial void LogRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignored Telegram update {UpdateId}: not a message in a private chat.")]
    private static partial void LogIgnored(ILogger logger, long updateId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't answer Telegram update {UpdateId} ({Outcome}): {Error}")]
    private static partial void LogReplyFailed(ILogger logger, long updateId, TelegramUpdateOutcome outcome, string error);
}
