using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Oylik.Server.Migrations
{
    /// <inheritdoc />
    public partial class DevicesPerInstallation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_Devices",
                table: "Devices");

            migrationBuilder.DropIndex(
                name: "IX_Devices_InstallationId",
                table: "Devices");

            migrationBuilder.AlterColumn<string>(
                name: "TokenHash",
                table: "Devices",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);

            // Terminal qatorlari yangi TokenHash formatiga: "terminal:{id}" → "terminal:{o'rnatma}:{id}" (TerminalDevices.TokenHashOf)
            migrationBuilder.Sql("""
                UPDATE "Devices"
                SET "TokenHash" = 'terminal:' || replace("InstallationId"::text, '-', '') || ':' || substr("TokenHash", 10)
                WHERE "TokenHash" LIKE 'terminal:%' AND "TokenHash" NOT LIKE 'terminal:%:%';
                """);

            migrationBuilder.AddPrimaryKey(
                name: "PK_Devices",
                table: "Devices",
                columns: new[] { "InstallationId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_Devices",
                table: "Devices");

            // Orqaga: eski format (64 belgiga sig'adi). Bir xil Id ikki o'rnatmada bo'lsa, PK(Id) tiklanmaydi — avval qo'lda hal qilinadi.
            migrationBuilder.Sql("""
                UPDATE "Devices"
                SET "TokenHash" = 'terminal:' || substr("TokenHash", 43)
                WHERE "TokenHash" LIKE 'terminal:%:%';
                """);

            migrationBuilder.AlterColumn<string>(
                name: "TokenHash",
                table: "Devices",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(100)",
                oldMaxLength: 100);

            migrationBuilder.AddPrimaryKey(
                name: "PK_Devices",
                table: "Devices",
                column: "Id");

            migrationBuilder.CreateIndex(
                name: "IX_Devices_InstallationId",
                table: "Devices",
                column: "InstallationId");
        }
    }
}
