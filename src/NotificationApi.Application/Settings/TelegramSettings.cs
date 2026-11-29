using System.Text.RegularExpressions;
using NotificationApi.Application.Common;
using NotificationApi.Domain.Settings;

namespace NotificationApi.Application.Settings;

/// <summary>What the Settings page shows for Telegram. The token is masked and never decrypted for display (AC70).</summary>
/// <param name="Configured">Whether a bot token is stored.</param>
/// <param name="MaskedBotToken">E.g. <c>••••••••x7Qz</c>, or null when not configured.</param>
/// <param name="BotUsername">The bot's username without <c>@</c>, or null when not configured.</param>
public sealed record TelegramSettingsView(bool Configured, string? MaskedBotToken, string? BotUsername)
{
    public static TelegramSettingsView From(AppSettings? settings) =>
        settings is { TelegramConfigured: true }
            ? new TelegramSettingsView(true, TelegramBotToken.Mask(settings.TelegramBotTokenHint), settings.TelegramBotUsername)
            : new TelegramSettingsView(false, null, null);
}

/// <param name="BotToken">The token from @BotFather.</param>
/// <param name="ConfirmedBotId">
/// The bot id the admin agreed to switch to after the "different bot" warning, or null. A token for a different bot
/// than the stored one is only saved when this matches its <c>getMe</c> id.
/// </param>
public sealed record SaveTelegramSettingsCommand(string? BotToken, long? ConfirmedBotId = null)
{
    public override string ToString() => $"SaveTelegramSettingsCommand {{ BotToken = (redacted), ConfirmedBotId = {ConfirmedBotId} }}";
}

/// <summary>The admin confirmed the "different bot" warning (<see cref="TelegramBotChange"/>).</summary>
/// <param name="PendingToken">The <see cref="TelegramBotChange.PendingToken"/> the warning carried (encrypted).</param>
/// <param name="BotId">The <see cref="TelegramBotChange.NewBotId"/> the warning named.</param>
public sealed record ConfirmTelegramBotCommand(string? PendingToken, long BotId)
{
    public override string ToString() => $"ConfirmTelegramBotCommand {{ PendingToken = (redacted), BotId = {BotId} }}";
}

/// <summary>Either the saved settings, or a warning that must be confirmed first.</summary>
public sealed record SaveTelegramOutcome(TelegramSettingsView? Saved, TelegramBotChange? NeedsConfirmation)
{
    public static SaveTelegramOutcome Done(TelegramSettingsView view) => new(view, null);

    public static SaveTelegramOutcome Confirm(TelegramBotChange change) => new(null, change);
}

/// <summary>
/// The token belongs to a different bot than the stored one (spec §6 "Changing the bot"): contacts linked to the old bot
/// must link again. Nothing is saved yet.
/// </summary>
/// <param name="PreviousUsername">The stored bot's username.</param>
/// <param name="NewUsername">The new token's bot.</param>
/// <param name="NewBotId">The new token's bot id, to send back with the confirmation.</param>
/// <param name="PendingToken">
/// The new token, encrypted with <see cref="ITimeLimitedProtector"/> for
/// <see cref="SaveTelegramSettings.PendingTokenPurpose"/>, so the confirmation form can carry it without the token ever
/// appearing in the page. It can be confirmed for <see cref="SaveTelegramSettings.ConfirmationLifetime"/> (15 minutes).
/// </param>
public sealed record TelegramBotChange(string? PreviousUsername, string NewUsername, long NewBotId, string PendingToken)
{
    public override string ToString() =>
        $"TelegramBotChange {{ PreviousUsername = {PreviousUsername}, NewUsername = {NewUsername}, NewBotId = {NewBotId}, PendingToken = (redacted) }}";
}

/// <summary>The decrypted token and its bot, for the Telegram channel and poller only. <see cref="ToString"/> redacts the token.</summary>
public sealed record TelegramBotCredentials(string BotToken, long BotId, string BotUsername)
{
    public override string ToString() => $"TelegramBotCredentials {{ BotToken = (redacted), BotId = {BotId}, BotUsername = {BotUsername} }}";
}

public static class TelegramFields
{
    public const string BotToken = "bot_token";
}

public static class TelegramErrors
{
    public static readonly Error NotConfigured = new("telegram.not_configured", "Telegram is not configured");

    public static readonly Error UnreadableToken = new(
        "telegram.token_unreadable",
        "The Telegram bot token can't be decrypted (the Data Protection keys in /data/keys may be missing or replaced). Enter it again on the Settings page");
}

internal static partial class TelegramBotToken
{
    public const int MaxLength = 128;

    private const int HintLength = 4;
    private const int MinLengthForHint = 12;

    public static string? Hint(string token) => token.Length >= MinLengthForHint ? token[^HintLength..] : null;

    public static string Mask(string? hint) => "••••••••" + (hint ?? string.Empty);

    /// <summary>
    /// A token is <c>&lt;bot id&gt;:&lt;secret&gt;</c> (e.g. <c>123456789:AAH…</c>). Checking the shape first also keeps
    /// anything that isn't a token out of the Bot API URL it becomes part of.
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> Validate(string? input, out string token)
    {
        token = input?.Trim() ?? string.Empty;
        if (token.Length == 0)
        {
            return new Dictionary<string, string[]> { [TelegramFields.BotToken] = ["The bot token is required."] };
        }

        return token.Length <= MaxLength && Shape().IsMatch(token)
            ? new Dictionary<string, string[]>()
            : new Dictionary<string, string[]>
            {
                [TelegramFields.BotToken] = ["That isn't a bot token. @BotFather gives one like 123456789:AAH… (digits, a colon, then letters, digits, - or _)."],
            };
    }

    [GeneratedRegex(@"^[0-9]{1,20}:[A-Za-z0-9_-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
