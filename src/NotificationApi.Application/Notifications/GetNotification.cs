using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Notifications;

/// <summary>
/// <c>GET /notifications/{id}</c> (spec §4.2, AC41): a notification and the current state of each of its deliveries,
/// in <see cref="Delivery.Position"/> order. Returns no message, title, address or provider id (no PII, spec §1).
/// </summary>
public sealed class GetNotification(INotificationRepository notifications)
{
    /// <returns>Null for an unknown or malformed id.</returns>
    public async Task<NotificationDetails?> HandleAsync(string? id, CancellationToken cancellationToken)
    {
        if (!NotificationId.TryParse(id, out var notificationId)
            || await notifications.FindAsync(notificationId, cancellationToken) is not { } notification)
        {
            return null;
        }

        var deliveries = await notifications.ListDeliveriesAsync(notificationId, cancellationToken);
        return NotificationDetails.From(notification, deliveries);
    }
}

/// <param name="NotificationId">E.g. <c>ntf_019a…</c>.</param>
/// <param name="Priority"><c>low</c>, <c>normal</c>, <c>high</c> or <c>critical</c>.</param>
/// <param name="Tag">The request's tag, or null.</param>
/// <param name="Source">The request's source, or null.</param>
/// <param name="CreatedAt">UTC, whole seconds.</param>
/// <param name="Deliveries">In the order of the 202 response.</param>
public sealed record NotificationDetails(
    string NotificationId,
    string Priority,
    string? Tag,
    string? Source,
    DateTimeOffset CreatedAt,
    IReadOnlyList<DeliveryDetails> Deliveries)
{
    public static NotificationDetails From(Notification notification, IEnumerable<Delivery> deliveries)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(deliveries);
        return new NotificationDetails(
            notification.Id.ToString(),
            WireNames.Of(notification.Priority),
            notification.Tag,
            notification.Source,
            WholeSeconds(notification.CreatedAt),
            [.. deliveries.OrderBy(d => d.Position).Select(DeliveryDetails.From)]);
    }

    /// <summary>UTC, truncated to the second (spec §4.2: "to the second").</summary>
    internal static DateTimeOffset WholeSeconds(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerSecond));
    }

    internal static DateTimeOffset? WholeSeconds(DateTimeOffset? value) => value is { } v ? WholeSeconds(v) : null;
}

/// <param name="DeliveryId">E.g. <c>dlv_019a…</c>, as in the 202.</param>
/// <param name="Contact">The contact's handle name, without <c>contact:</c>.</param>
/// <param name="Via">The top-level handle from <c>to</c>.</param>
/// <param name="Channel"><c>telegram</c> or <c>sms</c>.</param>
/// <param name="Status"><c>queued</c>, <c>sending</c>, <c>sent</c>, <c>retrying</c> or <c>failed</c>.</param>
/// <param name="Attempts">Attempts made so far (0 while first queued).</param>
/// <param name="LastError">The last failed attempt's error (masked, at most 500 characters), or null; always null once sent.</param>
/// <param name="NextAttemptAt">Set only while queued or retrying.</param>
/// <param name="LastAttemptAt">Null before the first attempt.</param>
/// <param name="CompletedAt">Set once sent or failed.</param>
public sealed record DeliveryDetails(
    string DeliveryId,
    string Contact,
    string Via,
    string Channel,
    string Status,
    int Attempts,
    string? LastError,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? CompletedAt)
{
    public static DeliveryDetails From(Delivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var waiting = delivery.Status is DeliveryStatus.Queued or DeliveryStatus.Retrying;
        return new DeliveryDetails(
            delivery.Id.ToString(),
            delivery.Contact.Name,
            delivery.Via.ToString(),
            WireNames.Of(delivery.Channel),
            WireNames.Of(delivery.Status),
            delivery.Attempts,
            // An error from an earlier attempt isn't the last attempt's once a retry has succeeded.
            delivery.Status == DeliveryStatus.Sent ? null : delivery.LastError,
            waiting ? NotificationDetails.WholeSeconds(delivery.NextAttemptAt) : null,
            NotificationDetails.WholeSeconds(delivery.LastAttemptAt),
            delivery.IsFinal ? NotificationDetails.WholeSeconds(delivery.CompletedAt) : null);
    }
}
