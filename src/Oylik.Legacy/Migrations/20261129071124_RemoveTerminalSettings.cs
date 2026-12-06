using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Oylik.Legacy.Migrations
{
    /// <inheritdoc />
    public partial class RemoveTerminalSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TerminalEnabled",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "TerminalLastSerial",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "TerminalPassword",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "TerminalRequireConfirm",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "TerminalSerial",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "TerminalUrl",
                table: "Settings");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "TerminalEnabled",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "TerminalLastSerial",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "TerminalPassword",
                table: "Settings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TerminalRequireConfirm",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TerminalSerial",
                table: "Settings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TerminalUrl",
                table: "Settings",
                type: "TEXT",
                nullable: true);
        }
    }
}
