using Microsoft.Extensions.Time.Testing;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Channels;
using NotificationApi.Application.Common;
using NotificationApi.Application.Contacts;
using NotificationApi.Application.Recipients;
using NotificationApi.Application.Tests.Fakes;
using NotificationApi.Domain.Audit;
using NotificationApi.Domain.Notifications;
using NotificationApi.Domain.Recipients;

namespace NotificationApi.Application.Tests.Contacts;

/// <summary><strong>Send test</strong> per channel on a contact's page (AC71, AC82, AC74).</summary>
public sealed class SendTestMessageTests
{
    private const string Number = "+353861234567";
    private const string Chat = "734118652";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryRecipients _contacts = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly Journal _journal = new();
    private readonly FakeChannel _sms = new(ChannelType.Sms);
    private readonly FakeChannel _telegram = new(ChannelType.Telegram);
    private readonly FakeChannelConfiguration _smsConfigured = new(ChannelType.Sms);
    private readonly FakeChannelConfiguration _telegramConfigured = new(ChannelType.Telegram);
    private readonly ListLogger<SendTestMessage> _log = new();

    public SendTestMessageTests()
    {
        var alice = Contact.Create(Handle.Contact("alice"), DisplayName.Create("Alice"), _time.GetUtcNow());
        alice.SetSmsNumber(PhoneNumber.Parse(Number), _time.GetUtcNow());
        alice.LinkTelegram(Chat, _time.GetUtcNow());
        _contacts.Add(alice);
        _contacts.Add(Contact.Create(Handle.Contact("carol"), DisplayName.Create("Carol"), _time.GetUtcNow()));
    }

    private SendTestMessage Send(params INotificationChannel[] channels) =>
        new(_contacts, channels, [_smsConfigured, _telegramConfigured], new AuditTrail(_audit, _time), _journal, _log);

    private SendTestMessage Send() => Send(_sms, _telegram);

    [Fact]
    public async Task AC71_A_test_sms_goes_inline_through_the_channel_and_reports_success()
    {
        var result = await Send().HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Sms, CancellationToken.None);

        result.Value.ShouldBe(new TestMessageOutcome(ChannelType.Sms, "+3538****567", true, null));
        var sent = _sms.Sent.ShouldHaveSingleItem();
        sent.ShouldBe(new OutboundMessage(Number, "Notification API", "Test message from Notification API.", "Notification API: Test message from Notification API."));
        _telegram.Sent.ShouldBeEmpty();
        _journal.Saves.ShouldBe(1);
        _journal.Queued.ShouldBeEmpty("no delivery events");
    }

    [Fact]
    public async Task AC71_A_test_telegram_message_is_formatted_for_telegram()
    {
        var result = await Send().HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Telegram, CancellationToken.None);

        result.Value.ShouldBe(new TestMessageOutcome(ChannelType.Telegram, "linked", true, null));
        var sent = _telegram.Sent.ShouldHaveSingleItem();
        (sent.Address, sent.Text).ShouldBe((Chat, "<b>Notification API</b>\nTest message from Notification API."));
    }

    [Fact]
    public async Task AC71_A_provider_error_is_reported_and_audited()
    {
        _sms.Answer = (_, _) => ChannelResult.Failed("SMS.to answered HTTP 401: Unauthenticated.");

        var result = await Send().HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Sms, CancellationToken.None);

        result.Value.ShouldBe(new TestMessageOutcome(ChannelType.Sms, "+3538****567", false, "SMS.to answered HTTP 401: Unauthenticated."));
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Summary.ShouldBe("Test SMS message to +3538****567: failed (SMS.to answered HTTP 401: Unauthenticated.)");
    }

    [Fact]
    public async Task A_channel_that_throws_is_reported_as_an_error()
    {
        var broken = new ThrowingChannel();

        var result = await Send(broken, _telegram).HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Sms, CancellationToken.None);

        result.Value.Sent.ShouldBeFalse();
        result.Value.Error.ShouldBe("The SMS channel failed unexpectedly (InvalidOperationException).");
    }

    [Fact]
    public async Task AC82_A_test_is_audited_as_send_on_the_contact_with_the_number_masked()
    {
        await Send().HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Sms, CancellationToken.None);
        await Send().HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Telegram, CancellationToken.None);

        _audit.Entries.Select(e => (e.Action, e.EntityType, e.EntityKey, e.Summary, e.HaUserId)).ShouldBe(
        [
            (AuditAction.Send, AuditEntityType.Contact, "contact:alice", "Test SMS message to +3538****567: sent", RecipientsHarness.Actor.HaUserId),
            (AuditAction.Send, AuditEntityType.Contact, "contact:alice", "Test Telegram message: sent", RecipientsHarness.Actor.HaUserId),
        ]);
    }

    [Fact]
    public async Task AC74_Logs_have_the_masked_number_and_never_the_number_chat_or_text()
    {
        await Send().HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Sms, CancellationToken.None);
        await Send().HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Telegram, CancellationToken.None);

        _log.Entries.ShouldContain(e => e.Text.Contains("+3538****567", StringComparison.Ordinal));
        _log.Entries.ShouldAllBe(e => !e.Text.Contains(Number) && !e.Text.Contains(Chat) && !e.Text.Contains(SendTestMessage.Body));
    }

    [Theory]
    [InlineData(ChannelType.Sms, "SMS.to isn't set up. Enter its API key on Settings first.")]
    [InlineData(ChannelType.Telegram, "The Telegram bot token isn't set. Set it on Settings first.")]
    public async Task AC71_An_unconfigured_channel_is_refused_before_anything_is_sent(ChannelType channel, string message)
    {
        _smsConfigured.Configured = false;
        _telegramConfigured.Configured = false;

        var result = await Send().HandleAsync(RecipientsHarness.Actor, "alice", channel, CancellationToken.None);

        result.Error.ShouldBe(new Error(TestMessageErrors.NotConfiguredCode, message));
        NothingHappened();
    }

    [Theory]
    [InlineData(ChannelType.Sms, "Carol has no SMS number yet.")]
    [InlineData(ChannelType.Telegram, "Carol isn't linked to Telegram yet.")]
    public async Task AC71_A_contact_without_the_endpoint_is_refused(ChannelType channel, string message)
    {
        var result = await Send().HandleAsync(RecipientsHarness.Actor, "carol", channel, CancellationToken.None);

        result.Error.ShouldBe(new Error(TestMessageErrors.NoEndpointCode, message));
        NothingHappened();
    }

    [Fact]
    public async Task AC71_An_unverified_endpoint_is_refused()
    {
        // Endpoints are verified when they are created (spec §6), so only a stored row could be unverified.
        var endpoint = _contacts.Contacts[0].EndpointFor(ChannelType.Telegram)!;
        typeof(Endpoint).GetProperty(nameof(Endpoint.VerifiedAt))!.GetSetMethod(nonPublic: true)!.Invoke(endpoint, [null]);

        var result = await Send().HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Telegram, CancellationToken.None);

        result.Error.ShouldBe(new Error(TestMessageErrors.NoEndpointCode, "Alice's Telegram endpoint isn't verified yet."));
        NothingHappened();
    }

    [Fact]
    public async Task A_channel_with_no_implementation_is_refused()
    {
        var result = await Send(_sms).HandleAsync(RecipientsHarness.Actor, "alice", ChannelType.Telegram, CancellationToken.None);

        result.Error.Code.ShouldBe(TestMessageErrors.UnavailableCode);
        NothingHappened();
    }

    [Fact]
    public async Task An_unknown_contact_is_not_found()
    {
        var result = await Send().HandleAsync(RecipientsHarness.Actor, "nobody", ChannelType.Sms, CancellationToken.None);

        result.Error.Code.ShouldBe(RecipientErrors.ContactNotFoundCode);
        NothingHappened();
    }

    private void NothingHappened()
    {
        _sms.Sent.ShouldBeEmpty();
        _telegram.Sent.ShouldBeEmpty();
        _audit.Entries.ShouldBeEmpty();
        _journal.Saves.ShouldBe(0);
    }

    private sealed class ThrowingChannel : INotificationChannel
    {
        public ChannelType Type => ChannelType.Sms;

        public Task<ChannelResult> SendAsync(OutboundMessage message, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("boom");
    }
}
