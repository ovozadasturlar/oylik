using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Oylik.Server.Migrations
{
    /// <inheritdoc />
    public partial class Terminals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TerminalTaps",
                columns: table => new
                {
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TerminalSerial = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SerialNo = table.Column<long>(type: "bigint", nullable: false),
                    OccurredAt = table.Column<long>(type: "bigint", nullable: false),
                    EmployeeNo = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ButtonStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Result = table.Column<int>(type: "integer", nullable: false),
                    EventId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReceivedAt = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TerminalTaps", x => new { x.InstallationId, x.TerminalSerial, x.SerialNo, x.OccurredAt });
                });

            migrationBuilder.CreateTable(
                name: "Terminals",
                columns: table => new
                {
                    InstallationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Serial = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Mode = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    OwnerAgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Firmware = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    LastIp = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                    Online = table.Column<bool>(type: "boolean", nullable: true),
                    LastSeenAt = table.Column<long>(type: "bigint", nullable: true),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    UsersCount = table.Column<int>(type: "integer", nullable: true),
                    FacesCount = table.Column<int>(type: "integer", nullable: true),
                    ClockDriftSec = table.Column<int>(type: "integer", nullable: true),
                    StatusAt = table.Column<long>(type: "bigint", nullable: true),
                    UpdatedAt = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Terminals", x => new { x.InstallationId, x.Serial });
                });

            migrationBuilder.CreateIndex(
                name: "IX_Terminals_InstallationId_DeviceId",
                table: "Terminals",
                columns: new[] { "InstallationId", "DeviceId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TerminalTaps");

            migrationBuilder.DropTable(
                name: "Terminals");
        }
    }
}
