using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Settings;
using NotificationApi.Application.Telegram;
using NotificationApi.Application.Tests.Fakes;
using NotificationApi.Domain.Notifications;
using NotificationApi.Domain.Settings;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Application.Tests.Telegram;

/// <summary>One poll of the update poller (spec §6 "Poller"): token, getUpdates from the offset, each update in order.</summary>
public sealed class PollTelegramUpdatesTests
{
    private const string BotToken = "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    private const long BotId = 123456789;

    private readonly RecipientsHarness _h = new();
    private readonly InMemoryTelegramLinks _links = new();
    private readonly InMemorySettings _settings = new();
    private readonly FakeSecretProtector _protector = new();
    private readonly FakeTelegramBotApi _telegram = new();
    private readonly ListLogger<PollTelegramUpdates> _log = new();

    public PollTelegramUpdatesTests() => _telegram.Bots[BotToken] = new TelegramBot(123456789, "home_alerts_bot");

    private PollTelegramUpdates Poll => new(
        new ReadTelegramBotToken(_settings, _protector),
        _telegram,
        new HandleTelegramUpdate(_h.Store, _links, _telegram, _h.Journal, new AuditTrail(_h.Audit, _h.Time), _h.Time, new ListLogger<HandleTelegramUpdate>()),
        _log);

    [Fact]
    public async Task Without_a_token_it_is_idle_and_calls_nothing()
    {
        (await Poll.HandleAsync(null, BotId, CancellationToken.None)).ShouldBe(TelegramPollResult.Idle);

        _telegram.GetUpdatesCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unreadable_token_is_a_failure()
    {
        SaveToken();
        _protector.Broken = true;

        var result = await Poll.HandleAsync(7, BotId, CancellationToken.None);

        (result.Kind, result.Error, result.NextOffset).ShouldBe((TelegramPollKind.Failed, TelegramErrors.UnreadableToken, (long?)7));
        _telegram.GetUpdatesCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Each_update_is_answered_in_order_and_the_next_offset_is_the_last_id_plus_one()
    {
        SaveToken();
        await _h.ContactAsync("alice", "Alice");
        var link = await new CreateTelegramLink(_h.Store, _links, _settings, _h.Journal, _h.Trail, _h.Time, new ListLogger<CreateTelegramLink>())
            .HandleAsync(RecipientsHarness.Actor, "alice", CancellationToken.None);
        var token = System.Web.HttpUtility.ParseQueryString(new Uri(link.Value.Url).Query)["start"];
        _telegram.Updates.Enqueue(Result<IReadOnlyList<TelegramUpdate>>.Success(
        [
            new TelegramUpdate(12, new TelegramIncomingMessage(1001, "private", $"/start {token}")),
            new TelegramUpdate(10, new TelegramIncomingMessage(2002, "private", "hi")),
            new TelegramUpdate(11, new TelegramIncomingMessage(-3003, "group", "hi")),
        ]));

        var result = await Poll.HandleAsync(10, BotId, CancellationToken.None);

        (result.Kind, result.NextOffset, result.Updates, result.BotId, result.BotUsername).ShouldBe((TelegramPollKind.Polled, (long?)13, 3, (long?)123456789, "home_alerts_bot"));
        _telegram.GetUpdatesCalls.ShouldBe([(BotToken, (long?)10)]);
        _telegram.Sent.Select(s => s.Message.ChatId).ShouldBe([2002L, 1001L]);
        _h.Store.Contacts.Single().EndpointFor(ChannelType.Telegram)!.Address.ShouldBe("1001");
    }

    [Fact]
    public async Task No_updates_keeps_the_offset()
    {
        SaveToken();

        (await Poll.HandleAsync(null, BotId, CancellationToken.None)).ShouldBe(TelegramPollResult.Polled(new TelegramBotCredentials(BotToken, 123456789, "home_alerts_bot"), null, 0));
        (await Poll.HandleAsync(42, BotId, CancellationToken.None)).NextOffset.ShouldBe(42);
    }

    [Fact]
    public async Task An_offset_for_another_bot_is_dropped_and_one_for_this_bot_is_kept()
    {
        SaveToken();

        var other = await Poll.HandleAsync(42, 987654321, CancellationToken.None);
        var same = await Poll.HandleAsync(42, BotId, CancellationToken.None);
        var unknown = await Poll.HandleAsync(42, null, CancellationToken.None);

        _telegram.GetUpdatesCalls.Select(c => c.Offset).ShouldBe([null, 42, null]);
        (other.NextOffset, other.BotId).ShouldBe(((long?)null, (long?)BotId), "the next offset is for the bot polled");
        same.NextOffset.ShouldBe(42);
        unknown.NextOffset.ShouldBeNull();
    }

    [Fact]
    public async Task A_telegram_error_is_returned_with_the_offset_unchanged()
    {
        SaveToken();
        _telegram.Updates.Enqueue(TelegramApiErrors.Rejected(409, "Conflict: terminated by other getUpdates request"));

        var result = await Poll.HandleAsync(5, BotId, CancellationToken.None);

        (result.Kind, result.NextOffset, result.BotId).ShouldBe((TelegramPollKind.Failed, (long?)5, (long?)123456789));
        TelegramApiErrors.HttpStatusOf(result.Error!).ShouldBe(409);
    }

    [Fact]
    public async Task An_update_that_crashes_is_skipped_and_reported()
    {
        SaveToken();
        _telegram.Updates.Enqueue(Result<IReadOnlyList<TelegramUpdate>>.Success(
        [
            new TelegramUpdate(20, new TelegramIncomingMessage(1, "private", "hi")),
            new TelegramUpdate(21, new TelegramIncomingMessage(1, "private", "/start AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")),
            new TelegramUpdate(22, new TelegramIncomingMessage(1, "private", "hi")),
        ]));
        var poll = new PollTelegramUpdates(new ReadTelegramBotToken(_settings, _protector), _telegram,
            new HandleTelegramUpdate(_h.Store, new ThrowingLinks(), _telegram, _h.Journal, _h.Trail, _h.Time, new ListLogger<HandleTelegramUpdate>()), _log);

        var result = await poll.HandleAsync(20, BotId, CancellationToken.None);

        (result.Kind, result.NextOffset, result.Error!.Code).ShouldBe((TelegramPollKind.Failed, (long?)22, "telegram.update_failed"));
        _telegram.Sent.Count.ShouldBe(1, "update 22 waits for the next poll");
        _log.Entries.ShouldHaveSingleItem().Level.ShouldBe(Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task Cancellation_is_not_swallowed()
    {
        SaveToken();
        _telegram.Updates.Enqueue(Result<IReadOnlyList<TelegramUpdate>>.Success([new TelegramUpdate(1, new TelegramIncomingMessage(1, "private", "/start AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"))]));
        using var cancelled = new CancellationTokenSource();
        var poll = new PollTelegramUpdates(new ReadTelegramBotToken(_settings, _protector), _telegram,
            new HandleTelegramUpdate(_h.Store, new ThrowingLinks(cancelled), _telegram, _h.Journal, _h.Trail, _h.Time, new ListLogger<HandleTelegramUpdate>()), _log);

        await Should.ThrowAsync<OperationCanceledException>(() => poll.HandleAsync(null, BotId, cancelled.Token));
    }

    private void SaveToken()
    {
        var row = AppSettings.CreateDefault(_h.Time.GetUtcNow());
        row.SetTelegram(_protector.Protect(BotToken), "Dsaw", 123456789, "home_alerts_bot", _h.Time.GetUtcNow());
        _settings.Add(row);
    }

    private sealed class ThrowingLinks(CancellationTokenSource? cancel = null) : ITelegramLinkRepository
    {
        public Task<TelegramLinkToken?> FindAsync(TelegramLinkId id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<TelegramLinkToken?> FindByHashAsync(byte[] tokenHash, CancellationToken cancellationToken)
        {
            if (cancel is not null)
            {
                await cancel.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }

            throw new InvalidOperationException("The database is locked.");
        }

        public Task<IReadOnlyList<TelegramLinkToken>> ListReplaceableAsync(Domain.Recipients.ContactId contactId, DateTimeOffset now, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TelegramLinkToken>> ListUnusedAsync(Domain.Recipients.ContactId? contactId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public void Add(TelegramLinkToken link) => throw new NotSupportedException();

        public void Remove(TelegramLinkToken link) => throw new NotSupportedException();
    }
}
