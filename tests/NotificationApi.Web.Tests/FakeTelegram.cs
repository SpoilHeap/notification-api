using System.Text.Json;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace NotificationApi.Web.Tests;

/// <summary>
/// A Telegram Bot API on WireMock (spec §6): <c>getMe</c> knows the bots added with <see cref="AddBot"/> and answers
/// <c>401 Unauthorized</c> for any other token, as Telegram does; <c>sendMessage</c> succeeds unless
/// <see cref="RejectSends"/> or <see cref="DelaySends"/> says otherwise. <c>getUpdates</c> is a short long poll: it
/// answers the messages added with <see cref="SendMessageToBot"/> that the <c>offset</c> hasn't confirmed yet, as soon as
/// there are any, or an empty list after <see cref="LongPoll"/>. Point the app at it with <see cref="UseIn"/>.
/// </summary>
internal sealed class FakeTelegram : IDisposable
{
    public const string Token = "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    public const string Secret = "AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    public const string OtherBotToken = "987654321:AAGotherotherotherotherotherotherot";

    /// <summary>How long an empty <c>getUpdates</c> waits (Telegram's is 25 s).</summary>
    public static readonly TimeSpan LongPoll = TimeSpan.FromMilliseconds(300);

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly Lock _lock = new();
    private readonly List<(long Id, string Json)> _pending = [];
    private long _lastUpdateId = 700_000_000;

    public FakeTelegram()
    {
        _server.Given(Request.Create().WithPath(new RegexMatcher("^/bot[^/]+/getMe$")).UsingGet()).AtPriority(100)
            .RespondWith(Json(401, """{"ok":false,"error_code":401,"description":"Unauthorized"}"""));
        _server.Given(Request.Create().WithPath(new RegexMatcher("^/bot[^/]+/sendMessage$")).UsingPost()).AtPriority(100)
            .RespondWith(Json(200, """{"ok":true,"result":{"message_id":4242}}"""));
        _server.Given(Request.Create().WithPath(new RegexMatcher("^/bot[^/]+/getUpdates$")).UsingPost()).AtPriority(100)
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(AnswerUpdatesAsync));
        AddBot(Token, 123456789, "home_alerts_bot");
        AddBot(OtherBotToken, 987654321, "other_bot");
    }

    public string Url => _server.Url!;

    /// <summary>The <c>sendMessage</c> bodies received, parsed, in order.</summary>
    public IReadOnlyList<JsonElement> Sends =>
        [.. _server.LogEntries.Where(e => e.RequestMessage!.Path.EndsWith("/sendMessage", StringComparison.Ordinal))
            .Select(e => JsonDocument.Parse(e.RequestMessage!.Body!).RootElement.Clone())];

    public IReadOnlyList<string> Paths => [.. _server.LogEntries.Select(e => e.RequestMessage!.Path)];

    /// <summary>Every path except the poller's <c>getUpdates</c>.</summary>
    public IReadOnlyList<string> PathsExceptPolling => [.. Paths.Where(p => !p.EndsWith("/getUpdates", StringComparison.Ordinal))];

    /// <summary>The <c>getUpdates</c> bodies received, parsed, in order.</summary>
    public IReadOnlyList<JsonElement> Polls =>
        [.. _server.LogEntries.Where(e => e.RequestMessage!.Path.EndsWith("/getUpdates", StringComparison.Ordinal))
            .Select(e => JsonDocument.Parse(e.RequestMessage!.Body!).RootElement.Clone())];

    /// <summary>
    /// A person sends <paramref name="text"/> to the bot (e.g. <c>/start &lt;token&gt;</c> after pressing Start), as
    /// Telegram delivers it in a <c>message</c> update. Returns the update id.
    /// </summary>
    public long SendMessageToBot(long chatId, string text, string chatType = "private")
    {
        lock (_lock)
        {
            var id = ++_lastUpdateId;
            var chat = chatType == "private"
                ? (object)new { id = chatId, type = chatType, first_name = "Alice" }
                : new { id = chatId, type = chatType, title = "Family" };
            var update = new
            {
                update_id = id,
                message = new
                {
                    message_id = id % 1000,
                    from = new { id = Math.Abs(chatId), is_bot = false, first_name = "Alice", language_code = "en" },
                    chat,
                    date = 1795796120,
                    text,
                    entities = new[] { new { offset = 0, length = text.Split(' ')[0].Length, type = "bot_command" } },
                },
            };
            _pending.Add((id, JsonSerializer.Serialize(update)));
            return id;
        }
    }

    /// <summary>Makes every <c>getUpdates</c> fail, e.g. 409 when another client polls the same bot.</summary>
    public void RejectUpdates(int status, string description) =>
        _server.Given(Request.Create().WithPath(new RegexMatcher("^/bot[^/]+/getUpdates$")).UsingPost()).AtPriority(1)
            .RespondWith(Json(status, JsonSerializer.Serialize(new { ok = false, error_code = status, description })));

    public void UseIn(NotificationApiFactory factory) => factory.Settings["Telegram:BaseUrl"] = Url;

    public void AddBot(string token, long id, string username) =>
        _server.Given(Request.Create().WithPath($"/bot{token}/getMe").UsingGet()).AtPriority(1)
            .RespondWith(Json(200, JsonSerializer.Serialize(new { ok = true, result = new { id, is_bot = true, first_name = username, username } })));

    public void RejectSends(int status, string description) =>
        _server.Given(Request.Create().WithPath(new RegexMatcher("^/bot[^/]+/sendMessage$")).UsingPost()).AtPriority(1)
            .RespondWith(Json(status, JsonSerializer.Serialize(new { ok = false, error_code = status, description })));

    public void DelaySends(TimeSpan delay) =>
        _server.Given(Request.Create().WithPath(new RegexMatcher("^/bot[^/]+/sendMessage$")).UsingPost()).AtPriority(1)
            .RespondWith(Json(200, """{"ok":true,"result":{"message_id":1}}""").WithDelay(delay));

    public void Dispose()
    {
        _server.Stop();
        _server.Dispose();
    }

    private async Task<string> AnswerUpdatesAsync(WireMock.IRequestMessage request)
    {
        using var body = JsonDocument.Parse(request.Body ?? "{}");
        var offset = body.RootElement.TryGetProperty("offset", out var o) ? o.GetInt64() : 0;
        var waited = TimeSpan.Zero;
        while (true)
        {
            lock (_lock)
            {
                _pending.RemoveAll(u => u.Id < offset); // confirmed
                if (_pending.Count > 0 || waited >= LongPoll)
                {
                    return $"{{\"ok\":true,\"result\":[{string.Join(',', _pending.Select(u => u.Json))}]}}";
                }
            }

            await Task.Delay(20);
            waited += TimeSpan.FromMilliseconds(20);
        }
    }

    private static IResponseBuilder Json(int status, string body) =>
        Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body);
}
