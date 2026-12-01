using NotificationApi.Application.Channels;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Tests.Fakes;

internal sealed class FakeChannelConfiguration(ChannelType channel) : IChannelConfiguration
{
    public ChannelType Channel { get; } = channel;

    public bool Configured { get; set; } = true;

    public Task<bool> IsConfiguredAsync(CancellationToken cancellationToken) => Task.FromResult(Configured);
}
