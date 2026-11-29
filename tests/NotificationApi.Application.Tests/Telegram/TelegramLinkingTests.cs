using System.Web;
using NotificationApi.Application.Common;
using NotificationApi.Application.Recipients;
using NotificationApi.Application.Settings;
using NotificationApi.Application.Telegram;
using NotificationApi.Application.Tests.Fakes;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Notifications;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Settings;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Application.Tests.Telegram;

/// <summary>
/// Linking a contact's Telegram chat (spec §6 "Linking" and "Updates the bot answers", AC60–AC63): creating the
/// one-time link, the bot's answers to <c>/start</c>, and the status the contact page polls.
/// </summary>
public sealed class TelegramLinkingTests
{
    private const string BotToken = "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw";
    private const long AliceChat = 734118652;

    private static readonly TelegramBotCredentials Bot = new(BotToken, 123456789, "home_alerts_bot");

    private readonly RecipientsHarness _h = new();
    private readonly InMemoryTelegramLinks _links;
    private readonly InMemorySettings _settings = new();
    private readonly FakeTelegramBotApi _telegram = new();
    private readonly ListLogger<HandleTelegramUpdate> _updateLog = new();
    private readonly ListLogger<CreateTelegramLink> _createLog = new();

    public TelegramLinkingTests()
    {
        _links = _h.Links; // shared with the harness's RemoveContactEndpoint
        _telegram.Bots[BotToken] = new TelegramBot(Bot.BotId, Bot.BotUsername);
        var row = AppSettings.CreateDefault(_h.Time.GetUtcNow());
        row.SetTelegram("protected:token", "Dsaw", Bot.BotId, Bot.BotUsername, _h.Time.GetUtcNow());
        _settings.Add(row);
    }

    private CreateTelegramLink Create => new(_h.Store, _links, _settings, _h.Journal, _h.Trail, _h.Time, _createLog);

    private HandleTelegramUpdate Handle => new(_h.Store, _links, _telegram, _h.Journal, _h.Trail, _h.Time, _updateLog);

    private GetTelegramLinkStatus Status => new(_h.Store, _links, _h.Time);

    private Contact Alice => _h.Store.Contacts.Single(c => c.Handle == Domain.Recipients.Handle.Contact("alice"));

    [Fact]
    public async Task AC60_Creating_a_link_returns_the_t_me_link_with_a_one_time_token_and_stores_only_its_hash()
    {
        await _h.ContactAsync("alice", "Alice");
        var saves = _h.Journal.Saves;

        var link = (await CreateAsync()).Value;

        var url = new Uri(link.Url);
        (url.Scheme, url.Host, url.AbsolutePath).ShouldBe(("https", "t.me", "/home_alerts_bot"));
        var token = HttpUtility.ParseQueryString(url.Query)["start"].ShouldNotBeNull();
        TelegramLinkToken.IsWellFormed(token).ShouldBeTrue();
        var stored = _links.Links.ShouldHaveSingleItem();
        (stored.Id, stored.ContactId, stored.ExpiresAt).ShouldBe((link.Id, Alice.Id, _h.Time.GetUtcNow().AddHours(24)));
        stored.TokenHash.ShouldBe(TelegramLinkToken.HashOf(token));
        link.ExpiresAt.ShouldBe(stored.ExpiresAt);
        link.ToString().ShouldNotContain(token);
        _h.Journal.Saves.ShouldBe(saves + 1);
    }

    [Fact]
    public async Task AC82_Creating_a_link_is_audited_and_logged_without_the_token()
    {
        await _h.ContactAsync("alice", "Alice");

        var link = (await CreateAsync()).Value;

        var entry = _h.Audit.Entries.Last();
        (entry.Action, entry.EntityType, entry.EntityKey, entry.HaUserDisplayName).ShouldBe((AuditAction.Create, AuditEntityType.TelegramLink, "contact:alice", "Alice Admin"));
        entry.Summary.ShouldBe("Telegram link created for @home_alerts_bot (expires 2026-11-28 16:15 UTC)");
        var token = TokenOf(link);
        entry.Summary.ShouldNotContain(token);
        _createLog.Entries.ShouldHaveSingleItem().Text.ShouldNotContain(token);
    }

    [Fact]
    public async Task Creating_a_link_needs_the_bot_token_and_an_existing_contact()
    {
        await _h.ContactAsync("alice", "Alice");
        (await new CreateTelegramLink(_h.Store, _links, new InMemorySettings(), _h.Journal, _h.Trail, _h.Time, _createLog)
            .HandleAsync(RecipientsHarness.Actor, "alice", CancellationToken.None)).Error.ShouldBe(TelegramLinkErrors.BotNotConfigured);
        TelegramLinkErrors.BotNotConfigured.Message.ShouldBe("Set the Telegram bot token on Settings first.");
        _settings.Row!.ClearTelegram(_h.Time.GetUtcNow());
        (await CreateAsync()).Error.ShouldBe(TelegramLinkErrors.BotNotConfigured);
        (await CreateAsync("nobody")).Error.Code.ShouldBe(RecipientErrors.ContactNotFoundCode);
        _links.Links.ShouldBeEmpty();
    }

    [Fact]
    public async Task Only_the_newest_link_works_and_expired_links_are_purged()
    {
        await _h.ContactAsync("alice", "Alice");
        await _h.ContactAsync("bob", "Bob");
        var bobOld = (await CreateAsync("bob")).Value;
        _h.Time.Advance(TimeSpan.FromHours(23));
        var bobCurrent = (await CreateAsync("bob")).Value;
        var aliceFirst = (await CreateAsync()).Value;
        var aliceUsed = aliceFirst;
        (await StartAsync(AliceChat, $"/start {TokenOf(aliceUsed)}")).ShouldBe(TelegramUpdateOutcome.Linked);
        var alicePending = (await CreateAsync()).Value;
        _h.Time.Advance(TimeSpan.FromHours(25)); // bobCurrent has expired by now

        var aliceNewest = (await CreateAsync()).Value;

        _links.Links.Select(l => l.Id).ShouldBe([aliceUsed.Id, aliceNewest.Id], ignoreOrder: true);
        (await StartAsync(1, $"/start {TokenOf(bobOld)}")).ShouldBe(TelegramUpdateOutcome.Refused);
        (await StartAsync(1, $"/start {TokenOf(bobCurrent)}")).ShouldBe(TelegramUpdateOutcome.Refused);
        (await StartAsync(AliceChat, $"/start {TokenOf(alicePending)}")).ShouldBe(TelegramUpdateOutcome.Refused, "replaced by the newest");
        (await StartAsync(AliceChat, $"/start {TokenOf(aliceNewest)}")).ShouldBe(TelegramUpdateOutcome.Linked);
    }

    [Fact]
    public async Task AC61_Start_with_a_valid_token_links_the_chat_as_verified_marks_the_token_used_and_confirms()
    {
        await _h.ContactAsync("alice", "Alice Smith");
        var link = (await CreateAsync()).Value;
        _h.Time.Advance(TimeSpan.FromMinutes(3));

        (await StartAsync(AliceChat, $"/start {TokenOf(link)}")).ShouldBe(TelegramUpdateOutcome.Linked);

        var endpoint = Alice.EndpointFor(ChannelType.Telegram).ShouldNotBeNull();
        (endpoint.Address, endpoint.VerifiedAt).ShouldBe(("734118652", (DateTimeOffset?)_h.Time.GetUtcNow()));
        _links.Links.Single().UsedAt.ShouldBe(_h.Time.GetUtcNow());
        var reply = _telegram.Sent.ShouldHaveSingleItem();
        reply.Token.ShouldBe(BotToken);
        reply.Message.ShouldBe(new TelegramOutgoingMessage(AliceChat, "You're linked as Alice Smith. Notifications from Home Assistant will arrive here.", Html: false));
        (await Status.HandleAsync("alice", link.Id, CancellationToken.None)).Value.ShouldBe(new TelegramLinkStatus(TelegramLinkState.Linked, _h.Time.GetUtcNow()));
    }

    [Fact]
    public async Task Linking_is_audited_as_telegram_never_with_the_chat_id_and_keeps_the_recipients_revision()
    {
        await _h.ContactAsync("alice", "Alice");
        var revision = await _h.RevisionAsync();
        var queued = _h.Journal.Queued.Count;
        var first = (await CreateAsync()).Value;

        await StartAsync(AliceChat, $"/start {TokenOf(first)}");
        await StartAsync(AliceChat, $"/start {TokenOf((await CreateAsync()).Value)}");
        await StartAsync(555, $"/start {TokenOf((await CreateAsync()).Value)}");

        var entries = _h.Audit.Entries.Where(e => e.EntityType == AuditEntityType.Contact && e.Action == AuditAction.Update).ToList();
        entries.Select(e => e.Summary).ShouldBe(["Telegram linked", "Telegram re-linked (same chat)", "Telegram re-linked: the previous chat was replaced"]);
        entries.ShouldAllBe(e => e.HaUserId == "telegram" && e.HaUserDisplayName == "Telegram" && e.EntityKey == "contact:alice");
        _h.Audit.Entries.ShouldAllBe(e => !e.Summary.Contains("734118652") && !e.Summary.Contains("555"));
        (await _h.RevisionAsync()).ShouldBe(revision, "endpoints aren't part of /recipients (§4.2)");
        _h.Journal.Queued.Count.ShouldBe(queued, "no recipients.changed event");
        _updateLog.Entries.ShouldAllBe(e => !e.Text.Contains("734118652") && !e.Text.Contains(TokenOf(first)));
    }

    [Fact]
    public async Task AC63_Re_linking_replaces_the_previous_chat_id()
    {
        await _h.ContactAsync("alice", "Alice");
        await StartAsync(AliceChat, $"/start {TokenOf((await CreateAsync()).Value)}");
        _h.Time.Advance(TimeSpan.FromDays(3));

        (await StartAsync(99887766, $"/start {TokenOf((await CreateAsync()).Value)}")).ShouldBe(TelegramUpdateOutcome.Linked);

        var endpoint = Alice.Endpoints.ShouldHaveSingleItem();
        (endpoint.Channel, endpoint.Address, endpoint.VerifiedAt).ShouldBe((ChannelType.Telegram, "99887766", (DateTimeOffset?)_h.Time.GetUtcNow()));
    }

    [Fact]
    public async Task Re_linking_keeps_the_routing()
    {
        await _h.ContactAsync("alice", "Alice");
        await StartAsync(AliceChat, $"/start {TokenOf((await CreateAsync()).Value)}");
        (await _h.SetRouting.HandleAsync(RecipientsHarness.Actor, "alice", new Dictionary<Priority, IReadOnlyList<ChannelType>> { [Priority.High] = [ChannelType.Telegram] }, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        await StartAsync(4242, $"/start {TokenOf((await CreateAsync()).Value)}");

        Alice.Routing.ChannelsFor(Priority.High).ShouldBe([ChannelType.Telegram]);
    }

    [Fact]
    public async Task AC62_A_used_token_gets_the_polite_reply_and_changes_nothing()
    {
        await _h.ContactAsync("alice", "Alice");
        var token = TokenOf((await CreateAsync()).Value);
        await StartAsync(AliceChat, $"/start {token}");
        var saves = _h.Journal.Saves;
        var audits = _h.Audit.Entries.Count;

        (await StartAsync(1234, $"/start {token}")).ShouldBe(TelegramUpdateOutcome.Refused);

        Alice.EndpointFor(ChannelType.Telegram)!.Address.ShouldBe("734118652");
        _telegram.Sent.Last().Message.ShouldBe(new TelegramOutgoingMessage(1234, "This link has expired or was already used. Ask for a new one.", Html: false));
        (_h.Journal.Saves, _h.Audit.Entries.Count).ShouldBe((saves, audits));
    }

    [Fact]
    public async Task A_start_delivered_again_from_the_chat_it_linked_is_answered_as_linked_and_changes_nothing()
    {
        // Telegram redelivers an update until a poll confirms it (e.g. after a restart, or a poll cut short).
        await _h.ContactAsync("alice", "Alice Smith");
        var link = (await CreateAsync()).Value;
        await StartAsync(AliceChat, $"/start {TokenOf(link)}");
        var linkedAt = _h.Time.GetUtcNow();
        var (saves, audits) = (_h.Journal.Saves, _h.Audit.Entries.Count);
        _h.Time.Advance(TimeSpan.FromMinutes(5));

        (await StartAsync(AliceChat, $"/start {TokenOf(link)}")).ShouldBe(TelegramUpdateOutcome.AlreadyLinked);

        _telegram.Sent.Last().Message.ShouldBe(new TelegramOutgoingMessage(AliceChat, "You're linked as Alice Smith. Notifications from Home Assistant will arrive here.", Html: false));
        (_h.Journal.Saves, _h.Audit.Entries.Count).ShouldBe((saves, audits));
        Alice.EndpointFor(ChannelType.Telegram)!.VerifiedAt.ShouldBe(linkedAt);
        _links.Links.Single().UsedAt.ShouldBe(linkedAt);
        _updateLog.Entries.ShouldAllBe(e => !e.Text.Contains("734118652"));
    }

    [Fact]
    public async Task A_used_token_sent_again_after_the_contact_was_linked_to_another_chat_is_refused()
    {
        await _h.ContactAsync("alice", "Alice");
        var first = TokenOf((await CreateAsync()).Value);
        await StartAsync(AliceChat, $"/start {first}");
        await StartAsync(555, $"/start {TokenOf((await CreateAsync()).Value)}");

        (await StartAsync(AliceChat, $"/start {first}")).ShouldBe(TelegramUpdateOutcome.Refused);

        Alice.EndpointFor(ChannelType.Telegram)!.Address.ShouldBe("555");
    }

    [Fact]
    public async Task A_token_deleted_while_linking_gets_the_polite_reply()
    {
        // E.g. Re-link was pressed at the same moment: the save finds the token row gone (a concurrency conflict).
        await _h.ContactAsync("alice", "Alice");
        var link = (await CreateAsync()).Value;
        _h.Journal.ConflictNextTrySave = true;

        (await StartAsync(AliceChat, $"/start {TokenOf(link)}")).ShouldBe(TelegramUpdateOutcome.Refused);

        _telegram.Sent.Single().Message.Text.ShouldBe(TelegramReplies.Refused);
        _h.Journal.Steps.Last().ShouldBe("conflict");
        _updateLog.Entries.ShouldContain(e => e.Text.StartsWith("Refused a Telegram link: the token is gone: it was replaced or deleted meanwhile.", StringComparison.Ordinal));
        _updateLog.Entries.ShouldNotContain(e => e.Text.StartsWith("Linked Telegram", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC62_An_expired_token_gets_the_polite_reply_and_changes_nothing()
    {
        await _h.ContactAsync("alice", "Alice");
        var link = (await CreateAsync()).Value;
        _h.Time.Advance(TimeSpan.FromHours(24));
        var saves = _h.Journal.Saves;

        (await StartAsync(AliceChat, $"/start {TokenOf(link)}")).ShouldBe(TelegramUpdateOutcome.Refused);

        Alice.Endpoints.ShouldBeEmpty();
        _links.Links.Single().UsedAt.ShouldBeNull();
        _telegram.Sent.Single().Message.Text.ShouldBe(TelegramReplies.Refused);
        _h.Journal.Saves.ShouldBe(saves);
        (await Status.HandleAsync("alice", link.Id, CancellationToken.None)).Value.ShouldBe(new TelegramLinkStatus(TelegramLinkState.Expired, null));
    }

    [Theory]
    [InlineData("/start AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // well-formed, unknown
    [InlineData("/start not-a-token")]
    [InlineData("/start a b")]
    public async Task AC62_An_unknown_token_gets_the_polite_reply(string text)
    {
        await _h.ContactAsync("alice", "Alice");

        (await StartAsync(AliceChat, text)).ShouldBe(TelegramUpdateOutcome.Refused);

        _telegram.Sent.Single().Message.Text.ShouldBe("This link has expired or was already used. Ask for a new one.");
        Alice.Endpoints.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/start")]
    [InlineData("  /start  ")]
    [InlineData("/start@home_alerts_bot")]
    [InlineData("hello")]
    [InlineData("/help")]
    [InlineData("/started abc")]
    [InlineData("/start@other_bot AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // addressed to another bot
    [InlineData(null)] // a photo or sticker
    public async Task Plain_start_or_any_other_message_gets_the_help_reply(string? text)
    {
        (await StartAsync(AliceChat, text)).ShouldBe(TelegramUpdateOutcome.Help);

        _telegram.Sent.Single().Message.ShouldBe(new TelegramOutgoingMessage(AliceChat, "This bot sends notifications from Home Assistant. To receive them, open the link you were given.", Html: false));
    }

    [Theory]
    [InlineData("/start@home_alerts_bot {0}")]
    [InlineData("/start@HOME_ALERTS_BOT {0}")]
    [InlineData("/START {0}")]
    [InlineData("/start   {0}  ")]
    public async Task Start_variants_with_the_token_link_too(string format)
    {
        await _h.ContactAsync("alice", "Alice");
        var token = TokenOf((await CreateAsync()).Value);

        (await StartAsync(AliceChat, string.Format(System.Globalization.CultureInfo.InvariantCulture, format, token))).ShouldBe(TelegramUpdateOutcome.Linked);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("supergroup")]
    [InlineData("channel")]
    public async Task Messages_outside_private_chats_are_ignored_and_not_answered(string chatType)
    {
        await _h.ContactAsync("alice", "Alice");
        var link = (await CreateAsync()).Value;

        var outcome = await Handle.HandleAsync(Bot, new TelegramUpdate(1, new TelegramIncomingMessage(-100123, chatType, $"/start@home_alerts_bot {TokenOf(link)}")), CancellationToken.None);

        outcome.ShouldBe(TelegramUpdateOutcome.Ignored);
        _telegram.Sent.ShouldBeEmpty();
        Alice.Endpoints.ShouldBeEmpty();
        _links.Links.Single().IsUsed.ShouldBeFalse();
    }

    [Fact]
    public async Task Updates_without_a_message_are_ignored()
    {
        (await Handle.HandleAsync(Bot, new TelegramUpdate(1, null), CancellationToken.None)).ShouldBe(TelegramUpdateOutcome.Ignored);

        _telegram.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task Removing_telegram_unlinks_strips_routing_and_audits_without_the_chat_id()
    {
        await _h.ContactAsync("alice", "Alice");
        await StartAsync(AliceChat, $"/start {TokenOf((await CreateAsync()).Value)}");
        await _h.SetRouting.HandleAsync(RecipientsHarness.Actor, "alice", new Dictionary<Priority, IReadOnlyList<ChannelType>> { [Priority.High] = [ChannelType.Telegram] }, CancellationToken.None);
        var replies = _telegram.Sent.Count;

        (await _h.RemoveEndpoint.HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Telegram, CancellationToken.None)).Value.ShouldBeTrue();

        Alice.Endpoints.ShouldBeEmpty();
        Alice.Routing.ChannelsFor(Priority.High).ShouldBeEmpty();
        _h.Audit.Entries.Last().Summary.ShouldBe("Telegram endpoint removed (and from routing)");
        _telegram.Sent.Count.ShouldBe(replies, "the bot doesn't tell the person");
    }

    [Fact]
    public async Task Removing_telegram_revokes_the_contacts_unused_links()
    {
        await _h.ContactAsync("alice", "Alice", sms: "+353871234567");
        await _h.ContactAsync("bob", "Bob");
        var used = (await CreateAsync()).Value;
        await StartAsync(AliceChat, $"/start {TokenOf(used)}");
        var pending = (await CreateAsync()).Value;
        var bobs = (await CreateAsync("bob")).Value;

        (await _h.RemoveEndpoint.HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Sms, CancellationToken.None)).Value.ShouldBeTrue();
        _links.Links.Count.ShouldBe(3, "removing SMS leaves the Telegram links alone");
        (await _h.RemoveEndpoint.HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Telegram, CancellationToken.None)).Value.ShouldBeTrue();

        _links.Links.Select(l => l.Id).ShouldBe([used.Id, bobs.Id], ignoreOrder: true);
        (await StartAsync(AliceChat, $"/start {TokenOf(pending)}")).ShouldBe(TelegramUpdateOutcome.Refused);
        Alice.Endpoints.ShouldBeEmpty();
    }

    [Fact]
    public async Task One_chat_may_be_linked_to_several_contacts()
    {
        await _h.ContactAsync("alice", "Alice");
        await _h.ContactAsync("bob", "Bob");

        await StartAsync(AliceChat, $"/start {TokenOf((await CreateAsync()).Value)}");
        await StartAsync(AliceChat, $"/start {TokenOf((await CreateAsync("bob")).Value)}");

        _h.Store.Contacts.ShouldAllBe(c => c.EndpointFor(ChannelType.Telegram)!.Address == "734118652");
    }

    [Fact]
    public async Task A_reply_that_fails_is_logged_and_the_link_stays()
    {
        await _h.ContactAsync("alice", "Alice");
        var link = (await CreateAsync()).Value;
        _telegram.SendError = TelegramApiErrors.Rejected(403, "Forbidden: bot was blocked by the user");

        (await StartAsync(AliceChat, $"/start {TokenOf(link)}")).ShouldBe(TelegramUpdateOutcome.Linked);

        Alice.EndpointFor(ChannelType.Telegram).ShouldNotBeNull();
        _updateLog.Entries.ShouldContain(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Text.Contains("Telegram answered HTTP 403"));
    }

    [Fact]
    public async Task The_contact_page_sees_pending_until_used_and_nothing_for_replaced_or_other_contacts_links()
    {
        await _h.ContactAsync("alice", "Alice");
        await _h.ContactAsync("bob", "Bob");
        var first = (await CreateAsync()).Value;
        var bobs = (await CreateAsync("bob")).Value;

        (await Status.HandleAsync("alice", first.Id, CancellationToken.None)).Value.ShouldBe(new TelegramLinkStatus(TelegramLinkState.Pending, null));
        (await Status.HandleAsync("alice", bobs.Id, CancellationToken.None)).Error.ShouldBe(TelegramLinkErrors.NotFound);
        (await Status.HandleAsync("nobody", first.Id, CancellationToken.None)).Error.Code.ShouldBe(RecipientErrors.ContactNotFoundCode);
        await CreateAsync();
        (await Status.HandleAsync("alice", first.Id, CancellationToken.None)).Error.Code.ShouldBe(TelegramLinkErrors.NotFoundCode);
    }

    [Fact]
    public async Task Deleting_the_contact_before_start_refuses_the_link()
    {
        await _h.ContactAsync("alice", "Alice");
        var link = (await CreateAsync()).Value;
        _h.Store.Contacts.Clear(); // the database deletes its tokens too (cascade); here the token is left behind

        (await StartAsync(AliceChat, $"/start {TokenOf(link)}")).ShouldBe(TelegramUpdateOutcome.Refused);
        _updateLog.Entries.ShouldContain(e => e.Text.StartsWith("Refused a Telegram link: the token is for a contact that was not found.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/start abc", "abc")]
    [InlineData("/start@home_alerts_bot abc", "abc")]
    [InlineData("/start@Home_Alerts_BOT abc", "abc")]
    [InlineData("/start@other_bot abc", null)]
    [InlineData("/start@home_alerts_bot_2 abc", null)]
    [InlineData("/start\nabc", "abc")]
    [InlineData("/start", null)]
    [InlineData("/startabc", null)]
    [InlineData("start abc", null)]
    [InlineData(null, null)]
    public void The_start_parameter_is_read_as_telegram_sends_it(string? text, string? expected) =>
        HandleTelegramUpdate.StartParameter(text, "home_alerts_bot").ShouldBe(expected);

    private Task<Result<TelegramLink>> CreateAsync(string contact = "alice") =>
        Create.HandleAsync(RecipientsHarness.Actor, contact, CancellationToken.None);

    private Task<TelegramUpdateOutcome> StartAsync(long chatId, string? text) =>
        Handle.HandleAsync(Bot, new TelegramUpdate(1, new TelegramIncomingMessage(chatId, TelegramIncomingMessage.PrivateChat, text)), CancellationToken.None);

    private static string TokenOf(TelegramLink link) => HttpUtility.ParseQueryString(new Uri(link.Url).Query)["start"]!;
}
