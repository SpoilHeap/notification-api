namespace NotificationApi.Infrastructure.Telegram;

/// <summary>Telegram Bot API connection settings (config section <c>Telegram</c>). The bot token is on the Settings page.</summary>
public sealed class TelegramOptions
{
    public const string SectionName = "Telegram";

    /// <summary>The Bot API: <c>{BaseUrl}bot&lt;token&gt;/&lt;method&gt;</c>.</summary>
    public Uri BaseUrl { get; set; } = new("https://api.telegram.org/");

    /// <summary>One attempt per call, with this timeout and no HTTP-level retry (engineering_standards.md §2.4).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);
}
