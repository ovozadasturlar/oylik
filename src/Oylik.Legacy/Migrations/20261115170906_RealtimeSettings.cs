using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Oylik.Legacy.Migrations
{
    /// <inheritdoc />
    public partial class RealtimeSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Bosqich 4: mavjud o'rnatmalar ham yangi defaultlar bilan (real-time va polling yoqilgan, 30 s).
            migrationBuilder.AddColumn<bool>(
                name: "PollingEnabled",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "PollingIntervalSeconds",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<bool>(
                name: "PollingOnlyWhenDisconnected",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "RealtimeEnabled",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PollingEnabled",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "PollingIntervalSeconds",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "PollingOnlyWhenDisconnected",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "RealtimeEnabled",
                table: "Settings");
        }
    }
}
