using Microsoft.Extensions.Logging;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Channels;
using NotificationApi.Application.Common;
using NotificationApi.Application.Recipients;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Application.Contacts;

/// <summary>The result of a test message that was attempted.</summary>
/// <param name="Channel">The channel it went through.</param>
/// <param name="MaskedAddress">The masked SMS number, or <c>linked</c> for Telegram (never the chat id).</param>
/// <param name="Sent">Whether the provider accepted it.</param>
/// <param name="Error">The provider's error when it didn't (already free of full numbers and secrets).</param>
public sealed record TestMessageOutcome(ChannelType Channel, string MaskedAddress, bool Sent, string? Error);

public static class TestMessageErrors
{
    public const string NotConfiguredCode = "test_message.not_configured";
    public const string NoEndpointCode = "test_message.no_endpoint";
    public const string UnavailableCode = "test_message.unavailable";

    public static Error NotConfigured(ChannelType channel) => new(NotConfiguredCode, channel == ChannelType.Telegram
        ? "The Telegram bot token isn't set. Set it on Settings first."
        : "SMS.to isn't set up. Enter its API key on Settings first.");

    public static Error NoEndpoint(ChannelType channel, string contactName) => new(NoEndpointCode, channel == ChannelType.Telegram
        ? $"{contactName} isn't linked to Telegram yet."
        : $"{contactName} has no SMS number yet.");

    public static Error NotVerified(ChannelType channel, string contactName) =>
        new(NoEndpointCode, $"{contactName}'s {ChannelNames.Of(channel)} endpoint isn't verified yet.");

    public static Error Unavailable(ChannelType channel) =>
        new(UnavailableCode, $"The {ChannelNames.Of(channel)} channel isn't available in this version of the add-on.");
}

/// <summary>
/// <strong>Send test</strong> on a contact's page (AC71): sends <see cref="Title"/> / <see cref="Body"/> to the
/// contact's verified endpoint for one channel, inline through the real <see cref="INotificationChannel"/>, so the page
/// can show the provider's answer. Like the webhook's <strong>Send test event</strong>, it bypasses the delivery queue:
/// no notification or delivery is stored, nothing is retried and no <c>delivery.*</c> event is sent. A channel that
/// isn't configured, or an endpoint that is missing or not verified, is refused before anything is sent. An attempt is
/// audited (<c>send</c>, entity type <c>Contact</c>, with the masked number and the outcome, AC82) and logged without the
/// number or the text (AC74).
/// </summary>
public sealed partial class SendTestMessage(
    IContactRepository contacts,
    IEnumerable<INotificationChannel> channels,
    IEnumerable<IChannelConfiguration> configurations,
    AuditTrail audit,
    IUnitOfWork unitOfWork,
    ILogger<SendTestMessage> logger)
{
    public const string Title = "Notification API";
    public const string Body = "Test message from Notification API.";

    /// <param name="actor">The HA user asking, from the Ingress identity headers.</param>
    /// <param name="contactName">The contact's handle name, as in its page URL.</param>
    /// <param name="channel">The channel to test.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    public async Task<Result<TestMessageOutcome>> HandleAsync(AuditActor actor, string contactName, ChannelType channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var found = await contacts.FindAsync(contactName, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var contact = found.Value;
        var endpoint = contact.EndpointFor(channel);
        if (endpoint is null)
        {
            return TestMessageErrors.NoEndpoint(channel, contact.Name.Value);
        }

        if (!endpoint.IsVerified)
        {
            return TestMessageErrors.NotVerified(channel, contact.Name.Value);
        }

        var configuration = configurations.FirstOrDefault(c => c.Channel == channel);
        if (configuration is null || !await configuration.IsConfiguredAsync(cancellationToken))
        {
            return TestMessageErrors.NotConfigured(channel);
        }

        var sender = channels.FirstOrDefault(c => c.Type == channel);
        if (sender is null)
        {
            return TestMessageErrors.Unavailable(channel);
        }

        var channelName = ChannelNames.Of(channel);
        var handle = contact.Handle.ToString();
        var message = new OutboundMessage(endpoint.Address, Title, Body, MessageFormatter.Render(channel, Title, Body));
        var result = await SendAsync(sender, message, channelName, cancellationToken);

        var shown = channel == ChannelType.Sms ? $" to {endpoint.MaskedAddress}" : string.Empty;
        audit.Record(actor, AuditAction.Send, AuditEntityType.Contact, handle,
            result.Succeeded ? $"Test {channelName} message{shown}: sent" : $"Test {channelName} message{shown}: failed ({result.Error})");
        await unitOfWork.SaveChangesAsync(cancellationToken);

        if (result.Succeeded)
        {
            LogSent(logger, actor.HaUserId, channelName, handle, endpoint.MaskedAddress);
        }
        else
        {
            LogFailed(logger, actor.HaUserId, channelName, handle, endpoint.MaskedAddress, result.Error!);
        }

        return new TestMessageOutcome(channel, endpoint.MaskedAddress, result.Succeeded, result.Error);
    }

    private async Task<ChannelResult> SendAsync(INotificationChannel sender, OutboundMessage message, string channelName, CancellationToken cancellationToken)
    {
        try
        {
            return await sender.SendAsync(message, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A channel bug is reported on the page, like any provider error.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogChannelCrashed(logger, channelName, ex);
            return ChannelResult.Failed($"The {channelName} channel failed unexpectedly ({ex.GetType().Name}).");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "HA user '{HaUserId}' sent a test {Channel} message to {Contact} ({MaskedAddress}): sent.")]
    private static partial void LogSent(ILogger logger, string haUserId, string channel, string contact, string maskedAddress);

    [LoggerMessage(Level = LogLevel.Information, Message = "HA user '{HaUserId}' sent a test {Channel} message to {Contact} ({MaskedAddress}): failed ({Error}).")]
    private static partial void LogFailed(ILogger logger, string haUserId, string channel, string contact, string maskedAddress, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "The {Channel} channel threw instead of returning a result.")]
    private static partial void LogChannelCrashed(ILogger logger, string channel, Exception exception);
}
