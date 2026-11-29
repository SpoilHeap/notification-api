using Microsoft.AspNetCore.DataProtection;
using NotificationApi.Application.Common;
using NotificationApi.Infrastructure.Security;

namespace NotificationApi.Infrastructure.Tests.Security;

/// <summary>The time-limited protector (e.g. the pending token of the "different bot" confirmation, spec §6).</summary>
public sealed class DataProtectionTimeLimitedProtectorTests
{
    private const string Purpose = "Telegram.PendingBotToken";

    private readonly EphemeralDataProtectionProvider _keys = new();

    [Fact]
    public void Round_trips_within_its_lifetime_without_the_value_in_clear()
    {
        var protector = new DataProtectionTimeLimitedProtector(_keys);

        var stored = protector.Protect(Purpose, "s3cret-token", TimeSpan.FromMinutes(15));

        stored.ShouldNotContain("s3cret-token");
        protector.Unprotect(Purpose, stored).Value.ShouldBe("s3cret-token");
    }

    [Fact]
    public void An_expired_value_is_unreadable()
    {
        var protector = new DataProtectionTimeLimitedProtector(_keys);

        var stored = protector.Protect(Purpose, "s3cret-token", TimeSpan.FromSeconds(-1));

        protector.Unprotect(Purpose, stored).Error.ShouldBe(SecretErrors.Unreadable);
    }

    [Fact]
    public void A_value_for_another_purpose_or_from_the_secrets_protector_is_unreadable()
    {
        var protector = new DataProtectionTimeLimitedProtector(_keys);

        protector.Unprotect(Purpose, protector.Protect("Other.Purpose", "s3cret-token", TimeSpan.FromMinutes(15))).Error.ShouldBe(SecretErrors.Unreadable);
        protector.Unprotect(Purpose, new DataProtectionSecretProtector(_keys).Protect("s3cret-token")).Error.ShouldBe(SecretErrors.Unreadable);
        new DataProtectionSecretProtector(_keys).Unprotect(protector.Protect(Purpose, "s3cret-token", TimeSpan.FromMinutes(15))).Error.ShouldBe(SecretErrors.Unreadable);
    }

    [Theory]
    [InlineData("not protected")]
    [InlineData("AAAA")]
    [InlineData("")]
    public void Garbage_is_unreadable(string value) =>
        new DataProtectionTimeLimitedProtector(_keys).Unprotect(Purpose, value).Error.ShouldBe(SecretErrors.Unreadable);
}
