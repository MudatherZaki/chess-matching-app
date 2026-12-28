using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChessApp.Backend.Migrations
{
    /// <inheritdoc />
    public partial class AddTournamentVenues : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "calendar_id",
                table: "tournaments",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "location_is_precise",
                table: "tournaments",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "venue_set_manually",
                table: "tournaments",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "website",
                table: "tournaments",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "import_states",
                columns: table => new
                {
                    key = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    last_run_at = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_import_states", x => x.key);
                });

            migrationBuilder.CreateIndex(
                name: "ix_tournaments_calendar_id",
                table: "tournaments",
                column: "calendar_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "import_states");

            migrationBuilder.DropIndex(
                name: "ix_tournaments_calendar_id",
                table: "tournaments");

            migrationBuilder.DropColumn(
                name: "calendar_id",
                table: "tournaments");

            migrationBuilder.DropColumn(
                name: "location_is_precise",
                table: "tournaments");

            migrationBuilder.DropColumn(
                name: "venue_set_manually",
                table: "tournaments");

            migrationBuilder.DropColumn(
                name: "website",
                table: "tournaments");
        }
    }
}
