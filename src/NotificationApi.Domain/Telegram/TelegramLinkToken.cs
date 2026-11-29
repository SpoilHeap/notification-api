using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using NotificationApi.Domain.Recipients;

namespace NotificationApi.Domain.Telegram;

/// <summary>
/// A one-time Telegram link for a contact (spec §6 "Linking", §7, AC60–AC63): the token goes in
/// <c>https://t.me/&lt;bot&gt;?start=&lt;token&gt;</c>, and pressing Start sends <c>/start &lt;token&gt;</c> to the bot.
/// Only the token's SHA-256 hash is stored. It works once (AC62), for <see cref="Lifetime"/> after it was created.
/// </summary>
public sealed class TelegramLinkToken
{
    public const int SizeInBytes = 32;

    /// <summary>32 bytes as unpadded base64url: letters, digits, <c>-</c> and <c>_</c>, all valid in a <c>start</c> parameter.</summary>
    public const int EncodedLength = 43;

    public const int HashSizeInBytes = SHA256.HashSizeInBytes;

    /// <summary>How long a link works (AC62).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private TelegramLinkToken(TelegramLinkId id, byte[] tokenHash, ContactId contactId, DateTimeOffset createdAt, DateTimeOffset expiresAt)
    {
        Id = id;
        TokenHash = tokenHash;
        ContactId = contactId;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
    }

    public TelegramLinkId Id { get; private set; }

    /// <summary>SHA-256 of the token's UTF-8 text. The token itself is never stored.</summary>
    public byte[] TokenHash { get; private set; }

    public ContactId ContactId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>When the link was used, or null while it is unused.</summary>
    public DateTimeOffset? UsedAt { get; private set; }

    public bool IsUsed => UsedAt is not null;

    /// <summary>
    /// Creates a link for <paramref name="contactId"/>. The caller shows <paramref name="token"/> once (in the page,
    /// never in a URL of this app or a log) and stores only the returned entity.
    /// </summary>
    public static TelegramLinkToken Issue(ContactId contactId, DateTimeOffset now, out string token)
    {
        token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SizeInBytes));
        return new TelegramLinkToken(TelegramLinkId.New(), HashOf(token), contactId, now, now + Lifetime);
    }

    /// <summary>True for text shaped like a link token, so anything else is refused before hashing.</summary>
    public static bool IsWellFormed([NotNullWhen(true)] string? token) =>
        token is { Length: EncodedLength } && Base64Url.IsValid(token, out var decodedLength) && decodedLength == SizeInBytes;

    /// <summary>The stored form of a token.</summary>
    public static byte[] HashOf(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;

    /// <summary>Unused and not expired: pressing Start now would link the contact.</summary>
    public bool IsUsable(DateTimeOffset now) => !IsUsed && !IsExpired(now);

    /// <summary>Marks the link used. Throws if it is used or expired (AC62).</summary>
    public void Use(DateTimeOffset now)
    {
        if (!IsUsable(now))
        {
            throw new InvalidOperationException(IsUsed ? "This Telegram link was already used." : "This Telegram link has expired.");
        }

        UsedAt = now;
    }

    public override string ToString() => $"TelegramLinkToken {{ Id = {Id}, ContactId = {ContactId}, ExpiresAt = {ExpiresAt:u}, Used = {IsUsed} }}";
}
