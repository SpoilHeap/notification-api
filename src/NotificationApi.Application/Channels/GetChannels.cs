using NotificationApi.Application.Notifications;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Channels;

/// <summary>
/// <c>GET /channels</c> (spec §4.2, AC42): every channel, in <see cref="ChannelType"/> order (telegram, then sms),
/// with whether it is configured. Telegram has no <see cref="IChannelConfiguration"/> yet, so it is always
/// <c>not_configured</c> until it ships.
/// </summary>
public sealed class GetChannels(IEnumerable<IChannelConfiguration> configurations)
{
    public async Task<IReadOnlyList<ChannelStatusView>> HandleAsync(CancellationToken cancellationToken)
    {
        var byChannel = configurations.ToDictionary(c => c.Channel);
        var result = new List<ChannelStatusView>();
        foreach (var channel in Enum.GetValues<ChannelType>())
        {
            var configured = byChannel.TryGetValue(channel, out var configuration)
                && await configuration.IsConfiguredAsync(cancellationToken);
            result.Add(new ChannelStatusView(WireNames.Of(channel), configured ? ChannelStatusView.Configured : ChannelStatusView.NotConfigured));
        }

        return result;
    }
}

/// <param name="Name"><c>telegram</c> or <c>sms</c>.</param>
/// <param name="Status"><see cref="Configured"/> or <see cref="NotConfigured"/>.</param>
public sealed record ChannelStatusView(string Name, string Status)
{
    public const string Configured = "configured";
    public const string NotConfigured = "not_configured";
}
