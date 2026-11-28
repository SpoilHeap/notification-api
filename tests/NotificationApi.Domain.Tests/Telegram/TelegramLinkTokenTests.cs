using System.Security.Cryptography;
using System.Text;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;

namespace NotificationApi.Domain.Tests.Telegram;

/// <summary>Telegram link tokens (spec §6 "Linking", §7, AC62): 32 random bytes, hashed, single-use, 24 h.</summary>
public sealed class TelegramLinkTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly ContactId Alice = ContactId.New();

    [Fact]
    public void Issuing_gives_a_43_character_base64url_token_and_stores_only_its_sha256_hash()
    {
        var link = TelegramLinkToken.Issue(Alice, Now, out var token);

        token.Length.ShouldBe(TelegramLinkToken.EncodedLength);
        token.ShouldMatch("^[A-Za-z0-9_-]{43}$"); // all valid in a t.me start parameter (at most 64 of these)
        TelegramLinkToken.IsWellFormed(token).ShouldBeTrue();
        link.TokenHash.ShouldBe(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        link.TokenHash.ShouldBe(TelegramLinkToken.HashOf(token));
        link.ToString().ShouldNotContain(token);
        (link.ContactId, link.CreatedAt, link.ExpiresAt, link.UsedAt).ShouldBe((Alice, Now, Now.AddHours(24), (DateTimeOffset?)null));
    }

    [Fact]
    public void Every_token_is_different()
    {
        var tokens = Enumerable.Range(0, 50).Select(_ => { TelegramLinkToken.Issue(Alice, Now, out var t); return t; }).ToList();

        tokens.Distinct().Count().ShouldBe(50);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 44 characters
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")] // padding
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA!")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")] // base64, not base64url
    public void Anything_else_is_not_a_token(string? text) => TelegramLinkToken.IsWellFormed(text).ShouldBeFalse();

    [Fact]
    public void AC62_A_link_expires_after_24_hours()
    {
        var link = TelegramLinkToken.Issue(Alice, Now, out _);

        link.IsUsable(Now.AddHours(24).AddTicks(-1)).ShouldBeTrue();
        link.IsExpired(Now.AddHours(24)).ShouldBeTrue();
        link.IsUsable(Now.AddHours(24)).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => link.Use(Now.AddHours(24))).Message.ShouldContain("expired");
        link.UsedAt.ShouldBeNull();
    }

    [Fact]
    public void AC62_A_link_works_once()
    {
        var link = TelegramLinkToken.Issue(Alice, Now, out _);

        link.Use(Now.AddMinutes(5));

        (link.IsUsed, link.UsedAt).ShouldBe((true, (DateTimeOffset?)Now.AddMinutes(5)));
        link.IsUsable(Now.AddMinutes(6)).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => link.Use(Now.AddMinutes(6))).Message.ShouldContain("already used");
        link.UsedAt.ShouldBe(Now.AddMinutes(5));
    }

    [Fact]
    public void The_id_prints_without_dashes_for_the_status_url()
    {
        var id = TelegramLinkId.New();

        id.ToString().ShouldBe(id.Value.ToString("N"));
        TelegramLinkId.New().ShouldNotBe(id);
    }
}
