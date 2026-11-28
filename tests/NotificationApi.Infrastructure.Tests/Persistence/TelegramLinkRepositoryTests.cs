using Microsoft.EntityFrameworkCore;
using NotificationApi.Domain.Recipients;
using NotificationApi.Domain.Telegram;
using NotificationApi.Infrastructure.Persistence;

namespace NotificationApi.Infrastructure.Tests.Persistence;

/// <summary>TelegramLinkTokens (spec §7): only the hash is stored, it is unique, and tokens go with their contact.</summary>
public sealed class TelegramLinkRepositoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Links_round_trip_and_are_found_by_id_and_hash()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        var alice = await AddContactAsync(database, "alice");
        var link = TelegramLinkToken.Issue(alice.Id, Now, out var token);
        await using (var db = database.CreateContext())
        {
            new TelegramLinkRepository(db).Add(link);
            await db.SaveChangesAsync(_ct);
        }

        await using (var db = database.CreateContext())
        {
            var links = new TelegramLinkRepository(db);
            var loaded = (await links.FindByHashAsync(TelegramLinkToken.HashOf(token), _ct)).ShouldNotBeNull();
            (loaded.Id, loaded.ContactId, loaded.CreatedAt, loaded.ExpiresAt, loaded.UsedAt).ShouldBe((link.Id, alice.Id, Now, Now.AddHours(24), (DateTimeOffset?)null));
            (await links.FindAsync(link.Id, _ct)).ShouldBeSameAs(loaded);
            (await links.FindByHashAsync(TelegramLinkToken.HashOf("other"), _ct)).ShouldBeNull();

            loaded.Use(Now.AddMinutes(1));
            await db.SaveChangesAsync(_ct);
        }

        await using (var db = database.CreateContext())
        {
            (await new TelegramLinkRepository(db).FindAsync(link.Id, _ct))!.UsedAt.ShouldBe(Now.AddMinutes(1));
            var stored = await db.Database.SqlQueryRaw<byte[]>("SELECT TokenHash AS Value FROM TelegramLinkTokens").SingleAsync(_ct);
            stored.ShouldBe(TelegramLinkToken.HashOf(token));
        }
    }

    [Fact]
    public async Task Replaceable_links_are_the_contacts_unused_ones_and_anyones_expired_unused_ones()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        var alice = await AddContactAsync(database, "alice");
        var bob = await AddContactAsync(database, "bob");
        var aliceUnused = TelegramLinkToken.Issue(alice.Id, Now, out _);
        var aliceUsed = TelegramLinkToken.Issue(alice.Id, Now, out _);
        aliceUsed.Use(Now);
        var bobFresh = TelegramLinkToken.Issue(bob.Id, Now.AddHours(10), out _);
        var bobExpired = TelegramLinkToken.Issue(bob.Id, Now.AddHours(-24), out _);
        var bobUsedExpired = TelegramLinkToken.Issue(bob.Id, Now.AddHours(-30), out _);
        bobUsedExpired.Use(Now.AddHours(-29));
        await using (var db = database.CreateContext())
        {
            db.TelegramLinkTokens.AddRange(aliceUnused, aliceUsed, bobFresh, bobExpired, bobUsedExpired);
            await db.SaveChangesAsync(_ct);
        }

        await using (var db = database.CreateContext())
        {
            (await new TelegramLinkRepository(db).ListReplaceableAsync(alice.Id, Now, _ct)).Select(l => l.Id)
                .ShouldBe([aliceUnused.Id, bobExpired.Id], ignoreOrder: true);
        }
    }

    [Fact]
    public async Task Deleting_a_contact_deletes_its_links()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        var alice = await AddContactAsync(database, "alice");
        await using (var db = database.CreateContext())
        {
            db.TelegramLinkTokens.Add(TelegramLinkToken.Issue(alice.Id, Now, out _));
            await db.SaveChangesAsync(_ct);
        }

        await using (var db = database.CreateContext())
        {
            var contacts = new ContactRepository(db);
            contacts.Remove((await contacts.FindByIdAsync(alice.Id, _ct)).ShouldNotBeNull());
            await db.SaveChangesAsync(_ct);
        }

        await using (var db = database.CreateContext())
        {
            (await db.TelegramLinkTokens.CountAsync(_ct)).ShouldBe(0);
        }
    }

    [Fact]
    public async Task Token_hashes_are_unique()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(_ct);
        var alice = await AddContactAsync(database, "alice");
        var first = TelegramLinkToken.Issue(alice.Id, Now, out _);
        await using var db = database.CreateContext();
        db.TelegramLinkTokens.Add(first);
        await db.SaveChangesAsync(_ct);
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO TelegramLinkTokens (Id, TokenHash, ContactId, CreatedAt, ExpiresAt) SELECT '00000000-0000-0000-0000-000000000001', TokenHash, ContactId, CreatedAt, ExpiresAt FROM TelegramLinkTokens",
            _ct).ShouldThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
    }

    private async Task<Contact> AddContactAsync(SqliteTestDatabase database, string name)
    {
        var contact = Contact.Create(Handle.Contact(name), DisplayName.Create(name), Now);
        contact.LinkTelegram("1001", Now);
        await using var db = database.CreateContext();
        new ContactRepository(db).Add(contact);
        await db.SaveChangesAsync(_ct);
        return contact;
    }
}
