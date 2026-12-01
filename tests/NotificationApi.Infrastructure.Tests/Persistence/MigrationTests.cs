using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NotificationApi.Infrastructure.Persistence;

namespace NotificationApi.Infrastructure.Tests.Persistence;

public sealed class MigrationTests : IDisposable
{
    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "notification-api-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Model_has_no_pending_changes()
    {
        // Fails when an entity or configuration changed without `dotnet ef migrations add` (README "Database migrations").
        using var db = new DesignTimeDbContextFactory().CreateDbContext([]);

        db.Database.HasPendingModelChanges().ShouldBeFalse("run: dotnet ef migrations add <Name> (see README)");
    }

    [Fact]
    public async Task Migrations_apply_cleanly_to_an_empty_database()
    {
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(TestContext.Current.CancellationToken);
        await using var db = database.CreateContext();

        (await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
        (await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken))
            .Select(m => m[15..]) // drop the timestamp prefix
            .ShouldBe(["InitialCreate", "AddWebhookAndInstance", "AddContactsGroupsAndAuditLog", "AddNotificationsDeliveriesAndSettings", "AddTelegramBotSettings", "AddTelegramLinkTokens", "AddRetention"]);
        (await db.ApiClients.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await db.Instances.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await db.Contacts.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await db.Groups.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await db.AuditLog.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await db.Notifications.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await db.Deliveries.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        (await db.Settings.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [Fact]
    public async Task AddRetention_converts_existing_audit_times_and_gives_existing_settings_30_days()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync(ct);
        await using (var db = new NotificationDbContext(new DbContextOptionsBuilder<NotificationDbContext>().UseSqlite(connection).Options))
        {
            await db.GetService<IMigrator>().MigrateAsync("AddTelegramLinkTokens", ct);
            // As v0.8.0 stored them: DateTimeOffset text.
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO "AuditLog" ("OccurredAt", "HaUserId", "HaUserDisplayName", "Action", "EntityType", "EntityKey", "Summary")
                VALUES ('2026-11-27 16:15:20.1234567+00:00', 'u', 'U', 'Create', 'Contact', 'contact:a', 'fractional'),
                       ('2026-11-28 09:00:00+00:00', 'u', 'U', 'Create', 'Contact', 'contact:b', 'whole seconds'),
                       ('2026-11-28 10:30:00+01:00', 'u', 'U', 'Create', 'Contact', 'contact:c', 'offset');
                INSERT INTO "Settings" ("Id", "UpdatedAt") VALUES (1, '2026-11-28 09:00:00+00:00');
                """,
                ct);

            await db.Database.MigrateAsync(ct);
        }

        await using (var db = new NotificationDbContext(new DbContextOptionsBuilder<NotificationDbContext>().UseSqlite(connection).Options))
        {
            (await db.AuditLog.OrderBy(e => e.Id).Select(e => e.OccurredAt).ToListAsync(ct)).ShouldBe(
            [
                new DateTimeOffset(2026, 11, 27, 16, 15, 20, 123, TimeSpan.Zero),
                new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 11, 28, 9, 30, 0, TimeSpan.Zero),
            ]);
            (await db.Settings.SingleAsync(ct)).RetentionDays.ShouldBe(30);
            (await db.Database.SqlQueryRaw<string>("SELECT typeof(\"OccurredAt\") AS Value FROM \"AuditLog\"").ToListAsync(ct)).ShouldAllBe(t => t == "integer");
            (await db.AuditLog.CountAsync(e => e.OccurredAt < new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero), ct)).ShouldBe(1);
        }
    }

    [Fact]
    public async Task AddRetention_can_be_reverted()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SqliteTestDatabase.CreateMigratedAsync(ct);
        await using var db = database.CreateContext();
        db.AuditLog.Add(Domain.Audit.AuditEntry.Record(new Domain.Audit.AuditActor("u", "U"), Domain.Audit.AuditAction.Create, Domain.Audit.AuditEntityType.Contact, "contact:a", "s",
            new DateTimeOffset(2026, 11, 27, 16, 15, 20, 123, TimeSpan.Zero)));
        await db.SaveChangesAsync(ct);

        await db.GetService<IMigrator>().MigrateAsync("AddTelegramLinkTokens", ct);

        (await db.Database.SqlQueryRaw<string>("SELECT \"OccurredAt\" AS Value FROM \"AuditLog\"").SingleAsync(ct)).ShouldBe("2026-11-27 16:15:20.123+00:00");
    }

    [Fact]
    public async Task Startup_migration_creates_the_database_in_the_data_path_and_is_idempotent()
    {
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddInfrastructure(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:DataPath"] = _dataPath })
                .Build())
            .BuildServiceProvider();

        await provider.MigrateDatabaseAsync(TestContext.Current.CancellationToken);
        await provider.MigrateDatabaseAsync(TestContext.Current.CancellationToken);

        File.Exists(Path.Combine(_dataPath, "notification-api.db")).ShouldBeTrue();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        (await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dataPath))
        {
            Directory.Delete(_dataPath, recursive: true);
        }
    }
}
