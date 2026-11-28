using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using NotificationApi.Application.Common;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Recipients;
using Polly.Timeout;

namespace NotificationApi.Infrastructure.Telegram;

/// <summary>
/// The Telegram Bot API (core.telegram.org/bots/api) over a typed <see cref="HttpClient"/>: one request per call to
/// <c>{BaseUrl}bot&lt;token&gt;/&lt;method&gt;</c>. Telegram answers <c>{"ok": true, "result": …}</c>, or
/// <c>{"ok": false, "error_code": 401, "description": "Unauthorized"}</c> with a matching HTTP status. The token is in
/// every URL, so the client is registered without HttpClient logging, logs nothing itself, and removes the token from
/// any text it returns (AC74).
/// </summary>
internal sealed class TelegramBotClient(HttpClient http) : ITelegramBotApi
{
    private const int MaxDescriptionLength = 200;
    private const string Redacted = "(redacted)";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // "<b>", not "<b>"
    };

    public async Task<Result<TelegramBot>> GetMeAsync(string botToken, CancellationToken cancellationToken)
    {
        var answer = await CallAsync<BotUser>(botToken, "getMe", body: null, cancellationToken);
        if (answer.IsFailure)
        {
            return answer.Error;
        }

        return answer.Value is { Id: { } id, Username: { Length: > 0 } username }
            ? new TelegramBot(id, username)
            : TelegramApiErrors.InvalidAnswer(200, "no bot id or username");
    }

    public async Task<Result<long?>> SendMessageAsync(string botToken, TelegramOutgoingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var body = new SendMessageRequest(
            message.ChatId,
            message.Text,
            message.Html ? "HTML" : null,
            new LinkPreviewOptions(IsDisabled: true));
        var answer = await CallAsync<SentMessage>(botToken, "sendMessage", body, cancellationToken);
        return answer.IsSuccess ? answer.Value?.MessageId : answer.Error;
    }

    /// <returns>The <c>result</c> of an <c>"ok": true</c> answer (null when there is none), or the error.</returns>
    private async Task<Result<T?>> CallAsync<T>(string botToken, string method, object? body, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(botToken);

        // "./" keeps the token's colon from reading as a URI scheme.
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri($"./bot{botToken}/{method}", UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var status = (int)response.StatusCode;
            var answer = await ReadAnswerAsync<T>(response, cancellationToken);
            if (answer is { Ok: true } && response.IsSuccessStatusCode)
            {
                return answer.Result;
            }

            if (answer is null && response.IsSuccessStatusCode)
            {
                return TelegramApiErrors.InvalidAnswer(status, "not JSON");
            }

            var description = Clean(answer?.Description, botToken) ?? response.ReasonPhrase ?? "no details";
            return TelegramApiErrors.Rejected(status, description);
        }
        catch (TimeoutRejectedException)
        {
            return TelegramApiErrors.Timeout;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TelegramApiErrors.Timeout; // HttpClient.Timeout
        }
        catch (HttpRequestException ex)
        {
            return TelegramApiErrors.Unreachable(Redact(ex.Message, botToken));
        }
    }

    private static async Task<Answer<T>?> ReadAnswerAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<Answer<T>>(Json, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null; // not JSON
        }
    }

    /// <summary>Telegram's description is stored and sent to HA: keep it short, mask numbers, and never echo the token.</summary>
    private static string? Clean(string? text, string botToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var cleaned = PhoneNumber.MaskAll(Redact(text.Trim(), botToken));
        return cleaned.Length <= MaxDescriptionLength ? cleaned : cleaned[..MaxDescriptionLength] + "…";
    }

    private static string Redact(string text, string botToken)
    {
        var secret = botToken[(botToken.IndexOf(':', StringComparison.Ordinal) + 1)..];
        var redacted = text.Replace(botToken, Redacted, StringComparison.Ordinal);
        return secret.Length >= 8 ? redacted.Replace(secret, Redacted, StringComparison.Ordinal) : redacted;
    }

    private sealed record Answer<T>(bool? Ok, T? Result, string? Description, int? ErrorCode);

    private sealed record BotUser(long? Id, string? Username);

    private sealed record SentMessage(long? MessageId);

    private sealed record SendMessageRequest(long ChatId, string Text, string? ParseMode, LinkPreviewOptions LinkPreviewOptions);

    private sealed record LinkPreviewOptions(bool IsDisabled);
}
