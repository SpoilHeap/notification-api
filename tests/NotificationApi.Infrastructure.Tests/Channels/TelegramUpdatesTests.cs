using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NotificationApi.Application.Telegram;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace NotificationApi.Infrastructure.Tests.Channels;

/// <summary>
/// <c>getUpdates</c> against WireMock (core.telegram.org/bots/api#getupdates, spec §6 "Poller"): the long-poll request,
/// parsing of Update/Message/Chat, errors, and a timeout long enough for the 25 s poll.
/// </summary>
public sealed class TelegramUpdatesTests : IDisposable
{
    private const string Token = "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";

    private readonly WireMockServer _telegram = WireMockServer.Start();
    private readonly List<ServiceProvider> _providers = [];

    [Fact]
    public async Task Get_updates_long_polls_for_messages_from_the_offset_and_parses_them()
    {
        Respond(200, """
            {"ok":true,"result":[
              {"update_id":700000001,"message":{"message_id":5,"from":{"id":734118652,"is_bot":false,"first_name":"Alice","language_code":"en"},
               "chat":{"id":734118652,"first_name":"Alice","type":"private"},"date":1795796120,
               "text":"/start AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","entities":[{"offset":0,"length":6,"type":"bot_command"}]}},
              {"update_id":700000002,"message":{"message_id":6,"chat":{"id":-1001234567890,"title":"Family","type":"supergroup"},"date":1795796121,"photo":[]}},
              {"update_id":700000003,"edited_message":{"message_id":5}}
            ]}
            """);

        var updates = await Api().GetUpdatesAsync(Token, 700000001, TestContext.Current.CancellationToken);

        updates.Value.ShouldBe(
        [
            new TelegramUpdate(700000001, new TelegramIncomingMessage(734118652, "private", "/start AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")),
            new TelegramUpdate(700000002, new TelegramIncomingMessage(-1001234567890, "supergroup", null)),
            new TelegramUpdate(700000003, null),
        ]);
        var request = _telegram.LogEntries.ShouldHaveSingleItem().RequestMessage!;
        (request.Method, request.Path).ShouldBe(("POST", $"/bot{Token}/getUpdates"));
        request.Body.ShouldBe("""{"offset":700000001,"timeout":25,"allowed_updates":["message"]}""");
    }

    [Fact]
    public async Task The_first_poll_has_no_offset()
    {
        Respond(200, """{"ok":true,"result":[]}""");

        (await Api().GetUpdatesAsync(Token, null, TestContext.Current.CancellationToken)).Value.ShouldBeEmpty();

        using var body = JsonDocument.Parse(_telegram.LogEntries.Single().RequestMessage!.Body!);
        body.RootElement.TryGetProperty("offset", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(409, """{"ok":false,"error_code":409,"description":"Conflict: terminated by other getUpdates request; make sure that only one bot instance is running"}""", "Telegram answered HTTP 409: Conflict: terminated by other getUpdates request; make sure that only one bot instance is running")]
    [InlineData(409, """{"ok":false,"error_code":409,"description":"Conflict: can't use getUpdates method while webhook is active; use deleteWebhook to delete the webhook first"}""", "Telegram answered HTTP 409: Conflict: can't use getUpdates method while webhook is active; use deleteWebhook to delete the webhook first")]
    [InlineData(401, """{"ok":false,"error_code":401,"description":"Unauthorized"}""", "Telegram answered HTTP 401: Unauthorized")]
    [InlineData(200, """{"ok":true,"result":{"id":1}}""", "Telegram answered HTTP 200 with an unexpected body (not JSON).")]
    [InlineData(200, """{"ok":true,"result":[{"message":{}}]}""", "Telegram answered HTTP 200 with an unexpected body (no list of updates).")]
    [InlineData(200, """{"ok":true}""", "Telegram answered HTTP 200 with an unexpected body (no list of updates).")]
    public async Task Errors_and_odd_answers_are_errors(int status, string body, string expected)
    {
        Respond(status, body);

        var updates = await Api().GetUpdatesAsync(Token, 1, TestContext.Current.CancellationToken);

        updates.Error.Message.ShouldBe(expected);
        _telegram.LogEntries.ShouldHaveSingleItem().RequestMessage!.Path.ShouldNotContain("deleteWebhook");
    }

    [Fact]
    public async Task The_long_poll_waits_past_the_usual_request_timeout()
    {
        _telegram.Given(Request.Create().UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("""{"ok":true,"result":[]}""").WithDelay(TimeSpan.FromSeconds(1)));
        var api = Api(timeout: "00:00:00.3");

        (await api.GetUpdatesAsync(Token, null, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        (await api.SendMessageAsync(Token, new TelegramOutgoingMessage(1, "x", Html: false), TestContext.Current.CancellationToken)).Error.ShouldBe(TelegramApiErrors.Timeout);
    }

    [Fact]
    public async Task Cancelling_the_poll_throws()
    {
        _telegram.Given(Request.Create().UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"ok":true,"result":[]}""").WithDelay(TimeSpan.FromSeconds(5)));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Should.ThrowAsync<OperationCanceledException>(() => Api().GetUpdatesAsync(Token, null, cancel.Token));
    }

    public void Dispose()
    {
        _providers.ForEach(p => p.Dispose());
        _telegram.Stop();
        _telegram.Dispose();
    }

    private void Respond(int status, string body) =>
        _telegram.Given(Request.Create().WithPath($"/bot{Token}/getUpdates").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body));

    private ITelegramBotApi Api(string timeout = "00:00:10")
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:DataPath"] = Path.GetTempPath(),
                ["Telegram:BaseUrl"] = _telegram.Url,
                ["Telegram:RequestTimeout"] = timeout,
            })
            .Build();
        var provider = new ServiceCollection().AddLogging().AddInfrastructure(configuration).BuildServiceProvider();
        _providers.Add(provider);
        return provider.GetRequiredService<ITelegramBotApi>();
    }
}
