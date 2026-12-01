using Microsoft.Extensions.Time.Testing;
using NotificationApi.Application.Audit;
using NotificationApi.Application.Common;
using NotificationApi.Application.Settings;
using NotificationApi.Application.Tests.Fakes;
using NotificationApi.Domain.Audit;

namespace NotificationApi.Application.Tests.Settings;

/// <summary>The retention setting on the Settings page (AC72, AC82).</summary>
public sealed class RetentionSettingsTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemorySettings _settings = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly Journal _journal = new();
    private readonly ListLogger<SaveRetentionSettings> _log = new();

    private SaveRetentionSettings Save => new(_settings, _journal, new AuditTrail(_audit, _time), _time, _log);

    private GetRetentionSettings Get => new(_settings);

    [Fact]
    public async Task AC72_Retention_defaults_to_30_days()
    {
        (await Get.HandleAsync(CancellationToken.None)).ShouldBe(new RetentionSettingsView(30));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("365", 365)]
    [InlineData(" 90 ", 90)]
    public async Task AC72_Retention_can_be_changed_from_1_to_365_days(string typed, int days)
    {
        var result = await Save.HandleAsync(RecipientsHarness.Actor, typed, CancellationToken.None);

        result.Value.ShouldBe(new RetentionSettingsView(days));
        (await Get.HandleAsync(CancellationToken.None)).Days.ShouldBe(days);
        _journal.Saves.ShouldBe(1);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("366")]
    [InlineData("-5")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("thirty")]
    [InlineData("7.5")]
    [InlineData("1e2")]
    public async Task AC72_Anything_else_is_refused_with_a_field_error_and_nothing_is_saved(string? typed)
    {
        var result = await Save.HandleAsync(RecipientsHarness.Actor, typed, CancellationToken.None);

        result.Error.Code.ShouldBe(Error.ValidationCode);
        result.Error.FieldErrors[RetentionFields.Days].ShouldBe(["Enter a whole number of days from 1 to 365."]);
        _settings.Row.ShouldBeNull();
        _audit.Entries.ShouldBeEmpty();
        _journal.Saves.ShouldBe(0);
    }

    [Fact]
    public async Task AC82_A_change_is_audited_and_an_unchanged_save_writes_nothing()
    {
        await Save.HandleAsync(RecipientsHarness.Actor, "30", CancellationToken.None);
        await Save.HandleAsync(RecipientsHarness.Actor, "90", CancellationToken.None);
        await Save.HandleAsync(RecipientsHarness.Actor, "90", CancellationToken.None);
        await Save.HandleAsync(RecipientsHarness.Actor, "1", CancellationToken.None);

        _audit.Entries.Select(e => (e.Action, e.EntityType, e.EntityKey, e.Summary)).ShouldBe(
        [
            (AuditAction.Update, AuditEntityType.Settings, "retention", "Retention changed from 30 days to 90 days"),
            (AuditAction.Update, AuditEntityType.Settings, "retention", "Retention changed from 90 days to 1 day"),
        ]);
        _audit.Entries.ShouldAllBe(e => e.HaUserId == RecipientsHarness.Actor.HaUserId);
        _journal.Saves.ShouldBe(2);
    }
}
