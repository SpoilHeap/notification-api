using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NotificationApi.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The retention setting (AC72), and audit times as Unix milliseconds so the retention purge (AC73) can compare
    /// them (SQLite can't compare DateTimeOffset text). Hand-edited: EF would rebuild the AuditLog table to change the
    /// column's type, which needs <c>PRAGMA foreign_keys = 0</c> outside the migration's transaction. Instead a new
    /// column is added, filled from the old one, and swapped in with SQLite's own <c>DROP COLUMN</c> and
    /// <c>RENAME COLUMN</c>, all inside the transaction. The new column keeps a <c>DEFAULT 0</c> from being added to a
    /// table with rows; EF always writes the value, so it is never used.
    /// </summary>
    public partial class AddRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RetentionDays",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 30); // AppSettings.DefaultRetentionDays, for an existing settings row

            migrationBuilder.AddColumn<long>(
                name: "OccurredAtUnixMs",
                table: "AuditLog",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            // Existing entries hold DateTimeOffset text such as "2026-11-27 16:15:20.1234567+00:00".
            migrationBuilder.Sql(
                """
                UPDATE "AuditLog"
                SET "OccurredAtUnixMs" = CAST(ROUND((julianday("OccurredAt") - 2440587.5) * 86400000.0) AS INTEGER);
                """);
            migrationBuilder.Sql("""ALTER TABLE "AuditLog" DROP COLUMN "OccurredAt";""");
            migrationBuilder.RenameColumn(
                name: "OccurredAtUnixMs",
                table: "AuditLog",
                newName: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_AuditLog_OccurredAt",
                table: "AuditLog",
                column: "OccurredAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditLog_OccurredAt",
                table: "AuditLog");

            migrationBuilder.AddColumn<string>(
                name: "OccurredAtText",
                table: "AuditLog",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
            migrationBuilder.Sql(
                """
                UPDATE "AuditLog"
                SET "OccurredAtText" = strftime('%Y-%m-%d %H:%M:%f', "OccurredAt" / 1000.0, 'unixepoch') || '+00:00';
                """);
            migrationBuilder.Sql("""ALTER TABLE "AuditLog" DROP COLUMN "OccurredAt";""");
            migrationBuilder.RenameColumn(
                name: "OccurredAtText",
                table: "AuditLog",
                newName: "OccurredAt");

            migrationBuilder.Sql("""ALTER TABLE "Settings" DROP COLUMN "RetentionDays";""");
        }
    }
}
