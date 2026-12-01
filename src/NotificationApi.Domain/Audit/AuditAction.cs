namespace NotificationApi.Domain.Audit;

public enum AuditAction
{
    Create,
    Update,
    Delete,

    /// <summary>A secret was shown in the UI (the API token).</summary>
    Reveal,

    /// <summary>Something was sent on demand (the webhook test event).</summary>
    Send,

    /// <summary>A secret was replaced with a new random one (the API token, spec §8.3 "Rotation").</summary>
    Rotate,
}
