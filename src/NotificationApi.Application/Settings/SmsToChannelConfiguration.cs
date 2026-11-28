using NotificationApi.Application.Channels;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Settings;

/// <summary>SMS is configured once an SMS.to API key is saved on the Settings page (the sender ID is optional).</summary>
public sealed class SmsToChannelConfiguration(ISettingsRepository settings) : IChannelConfiguration
{
    public ChannelType Channel => ChannelType.Sms;

    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken) =>
        (await settings.GetAsync(cancellationToken))?.SmsToConfigured == true;
}
