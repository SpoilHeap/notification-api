namespace NotificationApi.Domain.Telegram;

/// <summary>Identifies a <see cref="TelegramLinkToken"/>. Not secret: the contact page polls the link's status by it.</summary>
public readonly record struct TelegramLinkId(Guid Value)
{
    public static TelegramLinkId New() => new(Guid.CreateVersion7());

    public override string ToString() => Value.ToString("N");
}
