using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Oylik.Server.Migrations
{
    /// <inheritdoc />
    public partial class EventsOccurredAtTimestamptz : Migration
    {
        /// <summary>
        /// Events.OccurredAt: matn (DateTimeOffset "O", ikki format — +00:00 / +05:00; matn bo'yicha saralash xato) →
        /// timestamptz (UTC). Asl offset OccurredOffsetMinutes ga ko'chiriladi — DTO avvalgidek offset bilan qaytadi.
        /// Eski qatorlar saqlanadi; offset'siz/«Z» matn — 0.
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "OccurredOffsetMinutes",
                table: "Events",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.Sql(OffsetFromText);
            migrationBuilder.Sql(@"ALTER TABLE ""Events"" ALTER COLUMN ""OccurredAt"" TYPE timestamp with time zone USING ""OccurredAt""::timestamptz;");
        }

        /// <summary>Matn oxiridagi «±hh:mm» → daqiqa (docs/server-postgres.md dagi qo'lda SQL bilan bir xil).</summary>
        internal const string OffsetFromText = @"UPDATE ""Events"" SET ""OccurredOffsetMinutes"" =
    (CASE WHEN substring(""OccurredAt"" from '([+-])\d{2}:\d{2}$') = '-' THEN -1 ELSE 1 END)
    * (COALESCE(substring(""OccurredAt"" from '[+-](\d{2}):\d{2}$')::int, 0) * 60
       + COALESCE(substring(""OccurredAt"" from '[+-]\d{2}:(\d{2})$')::int, 0));";

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // timestamptz + offset → avvalgi "O" matni (yyyy-MM-ddTHH:mm:ss.fffffff±hh:mm)
            migrationBuilder.Sql(@"ALTER TABLE ""Events"" ALTER COLUMN ""OccurredAt"" TYPE character varying(40) USING
    to_char((""OccurredAt"" AT TIME ZONE 'UTC') + make_interval(mins => ""OccurredOffsetMinutes""), 'YYYY-MM-DD""T""HH24:MI:SS.US') || '0'
    || CASE WHEN ""OccurredOffsetMinutes"" < 0 THEN '-' ELSE '+' END
    || to_char(abs(""OccurredOffsetMinutes"") / 60, 'FM00') || ':' || to_char(abs(""OccurredOffsetMinutes"") % 60, 'FM00');");

            migrationBuilder.DropColumn(
                name: "OccurredOffsetMinutes",
                table: "Events");
        }
    }
}
