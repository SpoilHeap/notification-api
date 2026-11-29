using System.Globalization;
using Microsoft.Extensions.Logging;
using NotificationApi.Application.Channels;
using NotificationApi.Application.Settings;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Infrastructure.Channels;

/// <summary>
/// Telegram through the Bot API's <c>sendMessage</c> (spec §6 "Sending"), one attempt per call: the text is the HTML
/// <see cref="MessageFormatter"/> made (escaped and cut to 4096 characters), with <c>parse_mode=HTML</c> and link
/// previews off. <c>"ok": true</c> is sent, with <c>result.message_id</c> as the provider message id. The token is read
/// from the Settings store on every send, so a change applies without a restart. Logs carry neither the chat id, the
/// text nor the token (AC74).
/// </summary>
internal sealed partial class TelegramChannel(ITelegramBotApi telegram, ReadTelegramBotToken tokens, ILogger<TelegramChannel> logger) : INotificationChannel
{
    public ChannelType Type => ChannelType.Telegram;

    public async Task<ChannelResult> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var credentials = await tokens.HandleAsync(cancellationToken);
        if (credentials.IsFailure)
        {
            return ChannelResult.Failed(credentials.Error.Message);
        }

        if (!long.TryParse(message.Address, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId))
        {
            return ChannelResult.Failed("The Telegram chat id isn't a number. Link the contact again.");
        }

        var sent = await telegram.SendMessageAsync(credentials.Value.BotToken, new TelegramOutgoingMessage(chatId, message.Text, Html: true), cancellationToken);
        if (sent.IsFailure)
        {
            LogRejected(logger, sent.Error.Code);
            return ChannelResult.Failed(sent.Error.Message);
        }

        LogAccepted(logger, sent.Value);
        return ChannelResult.Sent(sent.Value?.ToString(CultureInfo.InvariantCulture));
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Telegram accepted the message (message id {MessageId}).")]
    private static partial void LogAccepted(ILogger logger, long? messageId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Telegram did not take the message ({ErrorCode}).")]
    private static partial void LogRejected(ILogger logger, string errorCode);
}
