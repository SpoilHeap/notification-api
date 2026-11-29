using NotificationApi.Application.Channels;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Settings;

/// <summary>Telegram is configured while a bot token is saved on the Settings page (spec §4.2, §6).</summary>
public sealed class TelegramChannelConfiguration(ISettingsRepository settings) : IChannelConfiguration
{
    public ChannelType Channel => ChannelType.Telegram;

    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken) =>
        (await settings.GetAsync(cancellationToken))?.TelegramConfigured == true;
}
