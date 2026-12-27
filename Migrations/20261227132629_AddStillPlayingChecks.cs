using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChessApp.Backend.Migrations
{
    /// <inheritdoc />
    public partial class AddStillPlayingChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "kept_open_since",
                table: "gatherings",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "still_playing_asked_at",
                table: "gatherings",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "still_playing_at",
                table: "gathering_members",
                type: "timestamp without time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "kept_open_since",
                table: "gatherings");

            migrationBuilder.DropColumn(
                name: "still_playing_asked_at",
                table: "gatherings");

            migrationBuilder.DropColumn(
                name: "still_playing_at",
                table: "gathering_members");
        }
    }
}
