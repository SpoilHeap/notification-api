using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NotificationApi.Application;
using NotificationApi.Application.Channels;
using NotificationApi.Application.Common;
using NotificationApi.Application.Settings;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Notifications;
using NotificationApi.Domain.Settings;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace NotificationApi.Infrastructure.Tests.Channels;

/// <summary>
/// Contract tests for the Telegram Bot API (core.telegram.org/bots/api, spec §6) against WireMock: <c>getMe</c> for
/// the Settings page and <c>sendMessage</c> for <see cref="Infrastructure.Channels.TelegramChannel"/>: request shape,
/// success parsing, error/timeout mapping, and the bot token kept out of every log and error (AC74).
/// </summary>
public sealed class TelegramChannelTests : IDisposable
{
    private const string Token = "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    private const string Secret = "AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    private const string ChatId = "734118652";

    private readonly WireMockServer _telegram = WireMockServer.Start();
    private readonly List<ServiceProvider> _providers = [];
    private readonly SettingsStub _settings = new();
    private readonly LogCapture _logs = new();

    public TelegramChannelTests() => _settings.Configure(Token);

    private static OutboundMessage Message => new(ChatId, "Door", "Opened <now>", MessageFormatter.Telegram("Door", "Opened <now>"));

    [Fact]
    public async Task Send_posts_send_message_with_html_and_no_link_preview_and_stores_the_message_id()
    {
        Respond("sendMessage", 200, """{"ok":true,"result":{"message_id":4242,"chat":{"id":734118652,"type":"private"},"date":1795796120,"text":"Door\nOpened <now>"}}""");

        var result = await SendAsync();

        result.Succeeded.ShouldBeTrue();
        result.ProviderMessageId.ShouldBe("4242");
        var request = _telegram.LogEntries.ShouldHaveSingleItem().RequestMessage.ShouldNotBeNull();
        (request.Method, request.Path).ShouldBe(("POST", $"/bot{Token}/sendMessage"));
        request.Headers!["Content-Type"].ShouldHaveSingleItem().ShouldStartWith("application/json");
        request.Body.ShouldBe("""{"chat_id":734118652,"text":"<b>Door</b>\nOpened &lt;now&gt;","parse_mode":"HTML","link_preview_options":{"is_disabled":true}}""");
    }

    [Fact]
    public async Task A_group_chat_id_is_sent_as_a_negative_number()
    {
        Respond("sendMessage", 200, """{"ok":true,"result":{"message_id":1}}""");

        await Channel().SendAsync(Message with { Address = "-1001234567890" }, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(_telegram.LogEntries.Single().RequestMessage!.Body!);
        body.RootElement.GetProperty("chat_id").GetInt64().ShouldBe(-1001234567890);
    }

    [Fact]
    public async Task The_token_is_read_on_every_send_so_changes_apply_without_a_restart()
    {
        const string NewToken = "123456789:AAFnewnewnewnewnewnewnewnewnewnewne";
        _telegram.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"ok":true,"result":{"message_id":1}}"""));
        var channel = Channel();

        await channel.SendAsync(Message, TestContext.Current.CancellationToken);
        _settings.Configure(NewToken);
        await channel.SendAsync(Message, TestContext.Current.CancellationToken);

        _telegram.LogEntries.Select(e => e.RequestMessage!.Path).ShouldBe([$"/bot{Token}/sendMessage", $"/bot{NewToken}/sendMessage"]);
    }

    [Fact]
    public async Task Not_configured_fails_without_calling_telegram()
    {
        _settings.Clear();

        var result = await SendAsync();

        result.Error.ShouldBe("Telegram is not configured");
        _telegram.LogEntries.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_chat_id_that_is_not_a_number_fails_without_calling_telegram()
    {
        var result = await Channel().SendAsync(Message with { Address = "@alice" }, TestContext.Current.CancellationToken);

        result.Error.ShouldBe("The Telegram chat id isn't a number. Link the contact again.");
        _telegram.LogEntries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(403, """{"ok":false,"error_code":403,"description":"Forbidden: bot was blocked by the user"}""", "Telegram answered HTTP 403: Forbidden: bot was blocked by the user")]
    [InlineData(400, """{"ok":false,"error_code":400,"description":"Bad Request: chat not found"}""", "Telegram answered HTTP 400: Bad Request: chat not found")]
    [InlineData(401, """{"ok":false,"error_code":401,"description":"Unauthorized"}""", "Telegram answered HTTP 401: Unauthorized")]
    [InlineData(429, """{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 5","parameters":{"retry_after":5}}""", "Telegram answered HTTP 429: Too Many Requests: retry after 5")]
    [InlineData(200, """{"ok":false,"error_code":400,"description":"Bad Request: message is too long"}""", "Telegram answered HTTP 200: Bad Request: message is too long")]
    [InlineData(502, "<html>Bad Gateway</html>", "Telegram answered HTTP 502: Bad Gateway")]
    [InlineData(500, "", "Telegram answered HTTP 500: Internal Server Error")]
    [InlineData(200, "<html>captive portal</html>", "Telegram answered HTTP 200 with an unexpected body (not JSON).")]
    [InlineData(200, "{}", "Telegram answered HTTP 200 with an unexpected body (no \"ok\": true).")]
    [InlineData(200, """{"ok":false}""", "Telegram answered HTTP 200 with an unexpected body (no \"ok\": true).")]
    [InlineData(200, """{"ok":false,"description":"  "}""", "Telegram answered HTTP 200 with an unexpected body (no \"ok\": true).")]
    [InlineData(400, "{}", "Telegram answered HTTP 400: Bad Request")]
    public async Task Errors_map_to_a_failed_result_with_telegrams_description(int status, string body, string expected)
    {
        Respond("sendMessage", status, body);

        var result = await SendAsync();

        result.Succeeded.ShouldBeFalse();
        result.Error.ShouldBe(expected);
    }

    [Fact]
    public async Task An_ok_answer_without_a_message_id_still_counts_as_sent()
    {
        // "ok": true means Telegram took it; retrying would send it twice.
        Respond("sendMessage", 200, """{"ok":true}""");

        var result = await SendAsync();

        result.Succeeded.ShouldBeTrue();
        result.ProviderMessageId.ShouldBeNull();
    }

    [Fact]
    public async Task A_description_that_echoes_the_token_is_redacted_and_long_ones_are_cut()
    {
        Respond("sendMessage", 400, JsonSerializer.Serialize(new { ok = false, error_code = 400, description = $"Bad Request: /bot{Token}/sendMessage " + new string('x', 1000) }));

        var error = (await SendAsync()).Error!;

        error.ShouldNotContain(Secret);
        error.ShouldStartWith("Telegram answered HTTP 400: Bad Request: /bot(redacted)/sendMessage");
        error.Length.ShouldBeLessThan(260);
    }

    [Fact]
    public async Task A_slow_answer_times_out_as_a_failed_attempt()
    {
        _telegram.Given(Request.Create().UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(2)));

        var result = await Channel(timeout: "00:00:00.200").SendAsync(Message, TestContext.Current.CancellationToken);

        result.Error.ShouldBe("Telegram did not answer in time.");
    }

    [Fact]
    public async Task Unreachable_is_a_failed_attempt_without_the_token()
    {
        var result = await Channel(baseUrl: "http://127.0.0.1:1/").SendAsync(Message, TestContext.Current.CancellationToken);

        result.Error!.ShouldStartWith("Telegram is unreachable:");
        result.Error.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_a_failure()
    {
        _telegram.Given(Request.Create().UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(2)));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Should.ThrowAsync<OperationCanceledException>(() => Channel().SendAsync(Message, cts.Token));
    }

    [Fact]
    public async Task Get_me_returns_the_bot_id_and_username()
    {
        Respond("getMe", 200, """{"ok":true,"result":{"id":123456789,"is_bot":true,"first_name":"Home alerts","username":"home_alerts_bot","can_join_groups":true}}""");

        var bot = await Api().GetMeAsync(Token, TestContext.Current.CancellationToken);

        bot.Value.ShouldBe(new TelegramBot(123456789, "home_alerts_bot"));
        var request = _telegram.LogEntries.ShouldHaveSingleItem().RequestMessage!;
        (request.Method, request.Path).ShouldBe(("GET", $"/bot{Token}/getMe"));
    }

    [Fact]
    public async Task Get_me_with_a_token_telegram_rejects_is_telegrams_error()
    {
        Respond("getMe", 401, """{"ok":false,"error_code":401,"description":"Unauthorized"}""");

        var bot = await Api().GetMeAsync(Token, TestContext.Current.CancellationToken);

        bot.Error.Message.ShouldBe("Telegram answered HTTP 401: Unauthorized");
        TelegramApiErrors.HttpStatusOf(bot.Error).ShouldBe(401);
    }

    [Theory]
    [InlineData(404, """{"ok":false,"error_code":404,"description":"Not Found"}""", "Telegram answered HTTP 404: Not Found")]
    [InlineData(502, "<html>Bad Gateway</html>", "Telegram answered HTTP 502: Bad Gateway")]
    [InlineData(200, "not json", "Telegram answered HTTP 200 with an unexpected body (not JSON).")]
    [InlineData(200, """{"ok":true,"result":{"id":1,"is_bot":true,"first_name":"x"}}""", "Telegram answered HTTP 200 with an unexpected body (no bot id or username).")]
    [InlineData(200, """{"ok":true}""", "Telegram answered HTTP 200 with an unexpected body (no bot id or username).")]
    public async Task Get_me_errors_and_odd_answers_are_errors(int status, string body, string expected)
    {
        Respond("getMe", status, body);

        (await Api().GetMeAsync(Token, TestContext.Current.CancellationToken)).Error.Message.ShouldBe(expected);
    }

    [Fact]
    public async Task Get_me_times_out()
    {
        _telegram.Given(Request.Create().UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(2)));

        var bot = await Api(timeout: "00:00:00.200").GetMeAsync(Token, TestContext.Current.CancellationToken);

        bot.Error.ShouldBe(TelegramApiErrors.Timeout);
    }

    [Fact]
    public async Task A_plain_text_message_has_no_parse_mode()
    {
        Respond("sendMessage", 200, """{"ok":true,"result":{"message_id":7}}""");

        var sent = await Api().SendMessageAsync(Token, new TelegramOutgoingMessage(734118652, "You're linked as Alice.", Html: false), TestContext.Current.CancellationToken);

        sent.Value.ShouldBe(7);
        _telegram.LogEntries.Single().RequestMessage!.Body.ShouldBe("""{"chat_id":734118652,"text":"You're linked as Alice.","link_preview_options":{"is_disabled":true}}""");
    }

    [Fact]
    public async Task AC74_Logs_never_contain_the_token_the_chat_or_the_text()
    {
        Respond("sendMessage", 200, """{"ok":true,"result":{"message_id":4242}}""");
        await SendAsync();
        Respond("sendMessage", 403, """{"ok":false,"error_code":403,"description":"Forbidden: bot was blocked by the user"}""");
        await SendAsync();
        Respond("getMe", 401, """{"ok":false,"error_code":401,"description":"Unauthorized"}""");
        await Api().GetMeAsync(Token, TestContext.Current.CancellationToken);
        _telegram.Reset();
        _telegram.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(2)));
        await Channel(timeout: "00:00:00.200").SendAsync(Message, TestContext.Current.CancellationToken);
        await Channel(baseUrl: "http://127.0.0.1:1/").SendAsync(Message, TestContext.Current.CancellationToken);

        _logs.Entries.ShouldNotBeEmpty();
        _logs.Entries.ShouldAllBe(e => !e.Contains(Secret) && !e.Contains("/bot") && !e.Contains(ChatId) && !e.Contains("Opened"));
    }

    [Fact]
    public void The_channel_is_registered_for_telegram()
    {
        using var scope = Provider().CreateScope();

        scope.ServiceProvider.GetServices<INotificationChannel>().Count(c => c.Type == ChannelType.Telegram).ShouldBe(1);
    }

    public void Dispose()
    {
        foreach (var provider in _providers)
        {
            provider.Dispose();
        }

        _telegram.Stop();
        _telegram.Dispose();
    }

    private void Respond(string method, int status, string body)
    {
        _telegram.Reset();
        _telegram.Given(Request.Create().WithPath($"/bot{Token}/{method}"))
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body));
    }

    private Task<ChannelResult> SendAsync() => Channel().SendAsync(Message, TestContext.Current.CancellationToken);

    private INotificationChannel Channel(string? baseUrl = null, string timeout = "00:00:10") =>
        Provider(baseUrl, timeout).CreateScope().ServiceProvider.GetServices<INotificationChannel>().Single(c => c.Type == ChannelType.Telegram);

    private ITelegramBotApi Api(string? baseUrl = null, string timeout = "00:00:10") =>
        Provider(baseUrl, timeout).GetRequiredService<ITelegramBotApi>();

    private ServiceProvider Provider(string? baseUrl = null, string timeout = "00:00:10")
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:DataPath"] = Path.GetTempPath(),
                ["Telegram:BaseUrl"] = baseUrl ?? _telegram.Url,
                ["Telegram:RequestTimeout"] = timeout,
            })
            .Build();
        var provider = new ServiceCollection()
            .AddLogging(l => l.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace))
            .AddApplication()
            .AddInfrastructure(configuration)
            .AddSingleton<ISettingsRepository>(_settings)
            .AddSingleton<ISecretProtector, PlainProtector>()
            .BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    private sealed class SettingsStub : ISettingsRepository
    {
        private AppSettings? _row;

        public void Configure(string token)
        {
            _row = AppSettings.CreateDefault(DateTimeOffset.UnixEpoch);
            _row.SetTelegram(token, null, 123456789, "home_alerts_bot", DateTimeOffset.UnixEpoch);
        }

        public void Clear() => _row = null;

        public Task<AppSettings?> GetAsync(CancellationToken cancellationToken) => Task.FromResult(_row);

        public void Add(AppSettings settings) => _row = settings;
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;

        public Result<string> Unprotect(string protectedValue) => protectedValue;
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

        public IReadOnlyCollection<string> Entries => _entries;

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(LogCapture sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(";", pairs.Select(p => $"{p.Key}={p.Value}")) : string.Empty;
                sink._entries.Enqueue($"{logLevel} {category}: {formatter(state, exception)} [{values}] {exception}");
            }
        }
    }
}
