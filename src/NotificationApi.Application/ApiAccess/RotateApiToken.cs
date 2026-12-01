using Microsoft.Extensions.Logging;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Discovery;
using NotificationApi.Domain.ApiClients;
using NotificationApi.Domain.Audit;

namespace NotificationApi.Application.ApiAccess;

/// <summary>
/// Replaces the HA integration's API token and re-publishes discovery with the new one (spec §8.3 "Rotation", AC75).
/// The old token stops working as soon as the new one is saved: there is no grace period. Rotation also recovers a
/// stored token that can't be decrypted (<see cref="ApiTokenErrors.Unrecoverable"/>), because it never reads the old one.
/// It's audited (action <c>rotate</c>); neither the audit entry nor the log ever holds a token (AC74).
/// </summary>
public sealed partial class RotateApiToken(
    IApiClientRepository clients,
    IUnitOfWork unitOfWork,
    ISecretProtector protector,
    AuditTrail audit,
    PublishDiscovery publishDiscovery,
    ApiTokenRotationGate gate,
    TimeProvider time,
    ILogger<RotateApiToken> logger)
{
    /// <param name="actor">The HA user rotating it, from the Ingress identity headers.</param>
    /// <param name="cancellationToken">Cancels the rotation before it's saved. The discovery attempt after it isn't cancelled.</param>
    /// <returns>The discovery outcome: the rotation itself always holds once this returns.</returns>
    public async Task<ApiTokenRotation> HandleAsync(AuditActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);

        // One rotation at a time, through the publish: otherwise a second rotation could save its token and then be
        // overtaken by the first one's publish, leaving HA with a token the API no longer accepts.
        using var _ = await gate.EnterAsync(cancellationToken);
        var token = ApiToken.Generate();
        var protectedToken = protector.Protect(token.Value);
        var client = await clients.FindByNameAsync(ApiClientNames.HomeAssistant, cancellationToken);
        if (client is null)
        {
            clients.Add(ApiClient.Create(ApiClientNames.HomeAssistant, token, protectedToken, time.GetUtcNow()));
        }
        else
        {
            client.RotateToken(token, protectedToken);
        }

        audit.Record(actor, AuditAction.Rotate, AuditEntityType.ApiToken, ApiClientNames.HomeAssistant, "API token rotated on the Integration page");
        await unitOfWork.SaveChangesAsync(cancellationToken);
        LogRotated(logger, ApiClientNames.HomeAssistant, actor.HaUserId);

        // Published only after the commit, so HA never receives a token the API doesn't accept yet. Not cancelled with
        // the request: once the old token is gone, HA should get the new one even if the browser has gone away. The
        // Supervisor client's own timeout bounds the wait.
        var discovery = await publishDiscovery.RepublishAsync(token, CancellationToken.None);
        return new ApiTokenRotation(discovery);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The API token for API client '{ClientName}' was rotated in the web UI by HA user '{HaUserId}'. The old token no longer works.")]
    private static partial void LogRotated(ILogger logger, string clientName, string haUserId);
}

/// <summary>The outcome of <see cref="RotateApiToken"/>: the new token is saved, and this is how discovery went.</summary>
/// <param name="Discovery">Published (HA should update the integration), Failed or Skipped (HA will ask to re-authenticate).</param>
public sealed record ApiTokenRotation(DiscoveryStatus Discovery)
{
    /// <summary>True when the Supervisor accepted the new message, so HA should pick up the token without the user.</summary>
    public bool Republished => Discovery.State == DiscoveryState.Published;
}
