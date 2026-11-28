using System.Text.Json;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace NotificationApi.Web.Tests;

/// <summary>
/// A Telegram Bot API on WireMock (spec §6): <c>getMe</c> knows the bots added with <see cref="AddBot"/> and answers
/// <c>401 Unauthorized</c> for any other token, as Telegram does; <c>sendMessage</c> succeeds unless
/// <see cref="RejectSends"/> or <see cref="DelaySends"/> says otherwise. Point the app at it with <see cref="UseIn"/>.
/// </summary>
internal sealed class FakeTelegram : IDisposable
{
    public const string Token = "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    public const string Secret = "AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    public const string OtherBotToken = "987654321:AAGotherotherotherotherotherotherot";

    private readonly WireMockServer _server = WireMockServer.Start();

    public FakeTelegram()
    {
        _server.Given(Request.Create().WithPath(new RegexMatcher("^/bot[^/]+/getMe$")).UsingGet()).AtPriority(100)
            .RespondWith(Json(401, """{"ok":false,"error_code":401,"description":"Unauthorized"}"""));
        _server.Given(Request.Create().WithPath(new RegexMatcher("^/bot[^/]+/sendMessage$")).UsingPost()).AtPriority(100)
            .RespondWith(Json(200, """{"ok":true,"result":{"message_id":4242}}"""));
        AddBot(Token, 123456789, "home_alerts_bot");
        AddBot(OtherBotToken, 987654321, "other_bot");
    }

    public string Url => _server.Url!;

    /// <summary>The <c>sendMessage</c> bodies received, parsed, in order.</summary>
    public IReadOnlyList<JsonElement> Sends =>
        [.. _server.LogEntries.Where(e => e.RequestMessage!.Path.EndsWith("/sendMessage", StringComparison.Ordinal))
            .Select(e => JsonDocument.Parse(e.RequestMessage!.Body!).RootElement.Clone())];

    public IReadOnlyList<string> Paths => [.. _server.LogEntries.Select(e => e.RequestMessage!.Path)];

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

    private static IResponseBuilder Json(int status, string body) =>
        Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body);
}
