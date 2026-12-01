using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NotificationApi.Application.ApiAccess;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Discovery;
using NotificationApi.Application.Tests.Fakes;
using NotificationApi.Domain.Audit;

namespace NotificationApi.Application.Tests.ApiAccess;

/// <summary>Token rotation (spec §8.3 "Rotation", AC75).</summary>
public sealed class RotateApiTokenTests : IDisposable
{
    private readonly InMemoryApiClients _clients = new();
    private readonly FakeSecretProtector _protector = new();
    private readonly FakeDiscoveryPublisher _publisher = new();
    private readonly DiscoveryStatusStore _status = new();
    private readonly ApiTokenRotationGate _gate = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly ListLogger<RotateApiToken> _logger = new();
    private readonly ListLogger<PublishDiscovery> _discoveryLogger = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero));

    private EnsureApiToken EnsureApiToken => new(_clients, _clients, _protector, _time, NullLogger<EnsureApiToken>.Instance);

    private VerifyApiToken VerifyApiToken => new(_clients, _clients, _time, NullLogger<VerifyApiToken>.Instance);

    private PublishDiscovery PublishDiscovery => new(
        EnsureApiToken,
        _publisher,
        _status,
        Options.Create(new DiscoveryOptions { Host = "a0d7b954-notification-api", Port = 8080, MaxAttempts = 3 }),
        _time,
        _discoveryLogger);

    private RotateApiToken UseCase => new(_clients, _clients, _protector, new AuditTrail(_audit, _time), PublishDiscovery, _gate, _time, _logger);

    [Fact]
    public async Task AC75_Rotation_replaces_the_token_so_the_old_one_is_rejected_and_the_new_one_accepted()
    {
        var old = (await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken)).Value;
        var client = _clients.Clients.Single();

        await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        var current = (await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken)).Value;
        current.Value.ShouldNotBe(old.Value);
        (await VerifyApiToken.HandleAsync(old.Value, TestContext.Current.CancellationToken)).Error.ShouldBe(ApiTokenErrors.Invalid);
        (await VerifyApiToken.HandleAsync(current.Value, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();

        // Same client row: its id and webhook registration are kept.
        _clients.Clients.ShouldHaveSingleItem().ShouldBeSameAs(client);
        client.ProtectedToken.ShouldNotContain(current.Value);
    }

    [Fact]
    public async Task AC75_Rotation_republishes_discovery_with_the_new_token()
    {
        await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken);

        var rotation = await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        var message = _publisher.Messages.ShouldHaveSingleItem();
        message.Service.ShouldBe(PublishDiscovery.ServiceName);
        message.Config.Host.ShouldBe("a0d7b954-notification-api");
        message.Config.Port.ShouldBe(8080);
        _clients.Clients.Single().Accepts(message.Config.Token).ShouldBeTrue();
        rotation.Republished.ShouldBeTrue();
        rotation.Discovery.ShouldBe(DiscoveryStatus.Published("uuid-1", 1, _time.GetUtcNow()));
        _status.Current.ShouldBe(rotation.Discovery);
    }

    [Fact]
    public async Task The_token_is_saved_before_discovery_is_published()
    {
        await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken);
        var savesAtPublish = -1;
        _publisher.OnPublish = _ => savesAtPublish = _clients.Saves;

        await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        savesAtPublish.ShouldBe(2, "HA may call the API as soon as it's told the new token"); // creation, then the rotation
    }

    [Fact]
    public async Task AC75_A_publish_failure_is_reported_once_and_the_rotation_still_holds()
    {
        var old = (await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken)).Value;
        _publisher.Returns(DiscoveryErrors.Unreachable("connection refused"));

        var rotation = await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        rotation.Republished.ShouldBeFalse();
        rotation.Discovery.State.ShouldBe(DiscoveryState.Failed);
        rotation.Discovery.Error!.ShouldContain("connection refused");
        _publisher.Messages.ShouldHaveSingleItem("a rotation waits for one attempt, with no retry");
        (await VerifyApiToken.HandleAsync(old.Value, TestContext.Current.CancellationToken)).IsFailure.ShouldBeTrue();
        (await VerifyApiToken.HandleAsync(_publisher.Messages[0].Config.Token.Value, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        _audit.Entries.ShouldHaveSingleItem().Action.ShouldBe(AuditAction.Rotate);
    }

    [Fact]
    public async Task Outside_ha_os_the_rotation_holds_and_discovery_is_skipped()
    {
        await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken);
        _publisher.IsConfigured = false;

        var rotation = await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        rotation.Discovery.State.ShouldBe(DiscoveryState.Skipped);
        rotation.Republished.ShouldBeFalse();
        _publisher.Messages.ShouldBeEmpty();
        _clients.Saves.ShouldBe(2);
    }

    [Fact]
    public async Task AC75_Rotation_recovers_a_stored_token_that_cannot_be_decrypted()
    {
        await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken);
        _protector.LoseKeys(_clients.Clients.Select(c => c.ProtectedToken));
        (await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken)).Error.ShouldBe(ApiTokenErrors.Unrecoverable);

        var rotation = await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        rotation.Republished.ShouldBeTrue();
        var recovered = await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken);
        recovered.IsSuccess.ShouldBeTrue();
        recovered.Value.Value.ShouldBe(_publisher.Messages.ShouldHaveSingleItem().Config.Token.Value);
    }

    [Fact]
    public async Task Rotation_without_a_token_yet_creates_one()
    {
        await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        var client = _clients.Clients.ShouldHaveSingleItem();
        client.Name.ShouldBe(ApiClientNames.HomeAssistant);
        client.Accepts(_publisher.Messages.ShouldHaveSingleItem().Config.Token).ShouldBeTrue();
    }

    [Fact]
    public async Task AC82_Rotation_is_audited_without_the_token()
    {
        var old = (await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken)).Value;

        await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditAction.Rotate);
        entry.EntityType.ShouldBe(AuditEntityType.ApiToken);
        entry.EntityKey.ShouldBe(ApiClientNames.HomeAssistant);
        entry.HaUserId.ShouldBe(RecipientsHarness.Actor.HaUserId);
        entry.HaUserDisplayName.ShouldBe(RecipientsHarness.Actor.DisplayName);
        entry.OccurredAt.ShouldBe(_time.GetUtcNow());
        entry.Summary.ShouldBe("API token rotated on the Integration page");
        var current = _publisher.Messages.Single().Config.Token.Value;
        entry.EntityKey.ShouldNotContain(current);
        entry.Summary.ShouldNotContain(current);
        entry.Summary.ShouldNotContain(old.Value);
    }

    [Fact]
    public async Task AC74_Rotation_logs_who_rotated_it_but_never_a_token()
    {
        var old = (await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken)).Value;

        await UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        var current = _publisher.Messages.Single().Config.Token.Value;
        _logger.Entries.ShouldContain(e => e.Text.Contains("rotated", StringComparison.Ordinal) && e.Text.Contains(RecipientsHarness.Actor.HaUserId, StringComparison.Ordinal));
        foreach (var (_, text) in _logger.Entries.Concat(_discoveryLogger.Entries))
        {
            text.ShouldNotContain(current);
            text.ShouldNotContain(old.Value);
        }
    }

    [Fact]
    public async Task A_second_rotation_waits_until_the_first_has_published_so_the_newest_token_is_published_last()
    {
        await EnsureApiToken.HandleAsync(TestContext.Current.CancellationToken);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _publisher.Hold = hold;

        var first = UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);
        (await _publisher.NextCallAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
        var savesDuringFirstPublish = _clients.Saves;
        var second = UseCase.HandleAsync(RecipientsHarness.Actor, TestContext.Current.CancellationToken);

        // The second rotation hasn't saved a token while the first is still publishing its own.
        _clients.Saves.ShouldBe(savesDuringFirstPublish);
        second.IsCompleted.ShouldBeFalse();

        hold.SetResult();
        await first;
        await second;

        _publisher.Messages.Count.ShouldBe(2);
        _clients.Clients.Single().Accepts(_publisher.Messages[^1].Config.Token).ShouldBeTrue();
        _clients.Clients.Single().Accepts(_publisher.Messages[0].Config.Token).ShouldBeFalse();
    }

    [Fact]
    public async Task Requires_the_ha_user() =>
        await Should.ThrowAsync<ArgumentNullException>(() => UseCase.HandleAsync(null!, TestContext.Current.CancellationToken));

    public void Dispose()
    {
        _publisher.Dispose();
        _status.Dispose();
        _gate.Dispose();
    }
}
