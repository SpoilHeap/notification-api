using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NotificationApi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegramBotSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "TelegramBotId",
                table: "Settings",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TelegramBotTokenHint",
                table: "Settings",
                type: "TEXT",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TelegramBotUsername",
                table: "Settings",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TelegramProtectedBotToken",
                table: "Settings",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TelegramBotId",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "TelegramBotTokenHint",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "TelegramBotUsername",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "TelegramProtectedBotToken",
                table: "Settings");
        }
    }
}
