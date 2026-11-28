using NotificationApi.Application.Common;

namespace NotificationApi.Application.Settings;

/// <summary>
/// The Telegram bot token, decrypted, with its bot, for the Telegram channel and the update poller. Read on every use,
/// so a change on the Settings page applies without a restart.
/// </summary>
public sealed class ReadTelegramBotToken(ISettingsRepository settings, ISecretProtector protector)
{
    public async Task<Result<TelegramBotCredentials>> HandleAsync(CancellationToken cancellationToken)
    {
        var row = await settings.GetAsync(cancellationToken);
        if (row is not { TelegramProtectedBotToken: { } protectedToken, TelegramBotId: { } botId, TelegramBotUsername: { } username })
        {
            return TelegramErrors.NotConfigured;
        }

        var token = protector.Unprotect(protectedToken);
        return token.IsSuccess ? new TelegramBotCredentials(token.Value, botId, username) : TelegramErrors.UnreadableToken;
    }
}
