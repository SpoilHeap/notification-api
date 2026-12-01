namespace NotificationApi.Domain.Settings;

/// <summary>
/// Runtime settings edited on the web UI's Settings page (spec §7 "Settings"): one row. Provider secrets are held
/// only in protected (encrypted) form; this type never sees the plaintext (ADR 0012).
/// </summary>
public sealed class AppSettings
{
    /// <summary>The single row's key.</summary>
    public const int SingletonId = 1;

    /// <summary>SMS.to accepts alphanumeric sender IDs of up to 11 characters, or numeric ones of up to 15.</summary>
    public const int MaxSmsToSenderIdLength = 15;

    /// <summary>Telegram usernames are 5–32 characters.</summary>
    public const int MaxTelegramUsernameLength = 32;

    /// <summary>How long notifications, deliveries and audit entries are kept by default (spec §2, AC72).</summary>
    public const int DefaultRetentionDays = 30;

    public const int MinRetentionDays = 1;

    public const int MaxRetentionDays = 365;

    private AppSettings(int id, DateTimeOffset updatedAt)
    {
        Id = id;
        UpdatedAt = updatedAt;
    }

    public int Id { get; private set; }

    /// <summary>
    /// The retention period in days (AC72): the daily purge deletes notifications, their deliveries and audit entries
    /// older than this (AC73). Between <see cref="MinRetentionDays"/> and <see cref="MaxRetentionDays"/>.
    /// </summary>
    public int RetentionDays { get; private set; } = DefaultRetentionDays;

    /// <summary>The SMS.to API key, encrypted with Data Protection. Null when SMS.to isn't configured.</summary>
    public string? SmsToProtectedApiKey { get; private set; }

    /// <summary>A hint for the UI (the key's last characters), so the full key never has to be decrypted to show it.</summary>
    public string? SmsToApiKeyHint { get; private set; }

    /// <summary>The sender shown on the phone. Null means the SMS.to account's default sender.</summary>
    public string? SmsToSenderId { get; private set; }

    /// <summary>The Telegram bot token, encrypted with Data Protection. Null when Telegram isn't configured.</summary>
    public string? TelegramProtectedBotToken { get; private set; }

    /// <summary>The token's last characters, for the masked display.</summary>
    public string? TelegramBotTokenHint { get; private set; }

    /// <summary>
    /// The bot's id from <c>getMe</c>. Kept when the token is removed, so a token for a different bot still gets the
    /// "contacts must link again" warning (spec §6).
    /// </summary>
    public long? TelegramBotId { get; private set; }

    /// <summary>The bot's username (without <c>@</c>), for the <c>t.me</c> link. Kept with <see cref="TelegramBotId"/>.</summary>
    public string? TelegramBotUsername { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool SmsToConfigured => SmsToProtectedApiKey is not null;

    public bool TelegramConfigured => TelegramProtectedBotToken is not null;

    public static AppSettings CreateDefault(DateTimeOffset now) => new(SingletonId, now);

    /// <summary>Sets the SMS.to credentials. A null <paramref name="protectedApiKey"/> keeps the stored key.</summary>
    public void SetSmsTo(string? protectedApiKey, string? apiKeyHint, string? senderId, DateTimeOffset now)
    {
        if (protectedApiKey is null && SmsToProtectedApiKey is null)
        {
            throw new InvalidOperationException("SMS.to needs an API key.");
        }

        if (senderId is { Length: > MaxSmsToSenderIdLength })
        {
            throw new ArgumentException($"At most {MaxSmsToSenderIdLength} characters.", nameof(senderId));
        }

        if (protectedApiKey is not null)
        {
            SmsToProtectedApiKey = protectedApiKey;
            SmsToApiKeyHint = apiKeyHint;
        }

        SmsToSenderId = string.IsNullOrWhiteSpace(senderId) ? null : senderId;
        UpdatedAt = now;
    }

    /// <summary>Sets the Telegram bot token and the bot it belongs to (from <c>getMe</c>).</summary>
    public void SetTelegram(string protectedBotToken, string? botTokenHint, long botId, string botUsername, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedBotToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(botUsername);
        if (botUsername.Length > MaxTelegramUsernameLength)
        {
            throw new ArgumentException($"At most {MaxTelegramUsernameLength} characters.", nameof(botUsername));
        }

        TelegramProtectedBotToken = protectedBotToken;
        TelegramBotTokenHint = botTokenHint;
        TelegramBotId = botId;
        TelegramBotUsername = botUsername;
        UpdatedAt = now;
    }

    /// <summary>
    /// Removes the Telegram bot token. The bot's id and username are kept, so a later token for another bot is
    /// recognised as a change of bot. Returns false when no token was set.
    /// </summary>
    public bool ClearTelegram(DateTimeOffset now)
    {
        if (TelegramProtectedBotToken is null)
        {
            return false;
        }

        TelegramProtectedBotToken = null;
        TelegramBotTokenHint = null;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Sets the retention period. Returns false when it was already <paramref name="days"/>.</summary>
    public bool SetRetentionDays(int days, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, MinRetentionDays);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(days, MaxRetentionDays);
        if (days == RetentionDays)
        {
            return false;
        }

        RetentionDays = days;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Removes the SMS.to credentials. Returns false when none were set.</summary>
    public bool ClearSmsTo(DateTimeOffset now)
    {
        if (SmsToProtectedApiKey is null && SmsToSenderId is null)
        {
            return false;
        }

        SmsToProtectedApiKey = null;
        SmsToApiKeyHint = null;
        SmsToSenderId = null;
        UpdatedAt = now;
        return true;
    }
}
