using NotificationApi.Application.Channels;
using NotificationApi.Application.Settings;
using NotificationApi.Application.Tests.Fakes;
using NotificationApi.Domain.Notifications;
using NotificationApi.Domain.Settings;

namespace NotificationApi.Application.Tests.Channels;

/// <summary><see cref="GetChannels"/> (spec §4.2, AC42): telegram then sms, configured when credentials are saved.</summary>
public sealed class GetChannelsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    private readonly InMemorySettings _settings = new();

    private GetChannels Get => new([new SmsToChannelConfiguration(_settings), new TelegramChannelConfiguration(_settings)]);

    [Fact]
    public async Task AC42_With_nothing_saved_both_channels_are_not_configured_telegram_first()
    {
        var channels = await Get.HandleAsync(CancellationToken.None);

        channels.ShouldBe([new ChannelStatusView("telegram", "not_configured"), new ChannelStatusView("sms", "not_configured")]);
    }

    [Fact]
    public async Task AC42_Sms_is_configured_once_an_api_key_is_saved()
    {
        var row = AppSettings.CreateDefault(Now);
        row.SetSmsTo("protected:key", null, senderId: null, Now);
        _settings.Add(row);

        var channels = await Get.HandleAsync(CancellationToken.None);

        channels.ShouldBe([new ChannelStatusView("telegram", "not_configured"), new ChannelStatusView("sms", "configured")]);
    }

    [Fact]
    public async Task AC42_Sms_is_not_configured_again_once_the_key_is_removed()
    {
        var row = AppSettings.CreateDefault(Now);
        row.SetSmsTo("protected:key", null, "Home", Now);
        row.ClearSmsTo(Now);
        _settings.Add(row);

        (await Get.HandleAsync(CancellationToken.None))[1].ShouldBe(new ChannelStatusView("sms", "not_configured"));
    }

    [Fact]
    public async Task AC42_Telegram_is_configured_while_a_bot_token_is_saved()
    {
        var row = AppSettings.CreateDefault(Now);
        row.SetTelegram("protected:token", "abcd", 123456789, "home_alerts_bot", Now);
        _settings.Add(row);

        (await Get.HandleAsync(CancellationToken.None)).ShouldBe([new ChannelStatusView("telegram", "configured"), new ChannelStatusView("sms", "not_configured")]);

        row.ClearTelegram(Now);
        (await Get.HandleAsync(CancellationToken.None))[0].ShouldBe(new ChannelStatusView("telegram", "not_configured"));
    }

    [Fact]
    public async Task A_channel_with_no_configuration_check_is_not_configured()
    {
        var row = AppSettings.CreateDefault(Now);
        row.SetTelegram("protected:token", "abcd", 123456789, "home_alerts_bot", Now);
        _settings.Add(row);

        var channels = await new GetChannels([new SmsToChannelConfiguration(_settings)]).HandleAsync(CancellationToken.None);

        channels[0].ShouldBe(new ChannelStatusView("telegram", "not_configured"));
    }

    [Fact]
    public async Task A_channel_reports_configured_through_its_own_check()
    {
        var get = new GetChannels([new StubConfiguration(ChannelType.Telegram, true), new SmsToChannelConfiguration(_settings)]);

        var channels = await get.HandleAsync(CancellationToken.None);

        channels.ShouldBe([new ChannelStatusView("telegram", "configured"), new ChannelStatusView("sms", "not_configured")]);
    }

    private sealed class StubConfiguration(ChannelType channel, bool configured) : IChannelConfiguration
    {
        public ChannelType Channel { get; } = channel;

        public Task<bool> IsConfiguredAsync(CancellationToken cancellationToken) => Task.FromResult(configured);
    }
}
