namespace NotificationApi.Application.Settings;

/// <summary>The Telegram section of the Settings page.</summary>
public sealed class GetTelegramSettings(ISettingsRepository settings)
{
    public async Task<TelegramSettingsView> HandleAsync(CancellationToken cancellationToken) =>
        TelegramSettingsView.From(await settings.GetAsync(cancellationToken));
}
