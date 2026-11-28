using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Channels;

/// <summary>
/// Whether a channel has what it needs to send (its credentials are saved), for <c>GET /channels</c> (AC42). One per
/// channel; a channel with no implementation registered counts as not configured. It never checks that the
/// credentials work.
/// </summary>
public interface IChannelConfiguration
{
    ChannelType Channel { get; }

    Task<bool> IsConfiguredAsync(CancellationToken cancellationToken);
}
