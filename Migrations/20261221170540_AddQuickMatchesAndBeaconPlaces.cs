using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChessApp.Backend.Migrations
{
    /// <inheritdoc />
    public partial class AddQuickMatchesAndBeaconPlaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Beacons now have to sit at a public place. Live ones from before
            // have none, so switch them off; players go live again by picking one.
            migrationBuilder.Sql(
                "UPDATE users SET is_available = false, availability_expires_at = NULL WHERE is_available = true;");

            migrationBuilder.AddColumn<string>(
                name: "beacon_place_kind",
                table: "users",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "beacon_place_name",
                table: "users",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "beacon_place_ref",
                table: "users",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "quick_match_requests",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sender_id = table.Column<Guid>(type: "uuid", nullable: false),
                    recipient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sender_board_count = table.Column<int>(type: "integer", nullable: false),
                    distance_km = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    responded_at = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    gathering_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp without time zone", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_quick_match_requests", x => x.id);
                    table.CheckConstraint("ck_quick_match_board_count", "sender_board_count >= 0");
                    table.CheckConstraint("ck_quick_match_different_users", "sender_id != recipient_id");
                    table.ForeignKey(
                        name: "fk_quick_match_requests_users_recipient_id",
                        column: x => x.recipient_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_quick_match_requests_users_sender_id",
                        column: x => x.sender_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_quick_match_requests_recipient_id",
                table: "quick_match_requests",
                column: "recipient_id");

            migrationBuilder.CreateIndex(
                name: "ix_quick_match_requests_sender_id",
                table: "quick_match_requests",
                column: "sender_id",
                unique: true,
                filter: "status = 'pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "quick_match_requests");

            migrationBuilder.DropColumn(
                name: "beacon_place_kind",
                table: "users");

            migrationBuilder.DropColumn(
                name: "beacon_place_name",
                table: "users");

            migrationBuilder.DropColumn(
                name: "beacon_place_ref",
                table: "users");
        }
    }
}
