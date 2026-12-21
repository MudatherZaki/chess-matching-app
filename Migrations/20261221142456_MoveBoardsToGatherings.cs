using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChessApp.Backend.Migrations
{
    /// <inheritdoc />
    public partial class MoveBoardsToGatherings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "board_count",
                table: "join_requests",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "board_count",
                table: "gathering_members",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Carry the old per-player flag over as one board in the gatherings
            // people are in now, so current gatherings keep their boards
            migrationBuilder.Sql(@"
                UPDATE gathering_members gm
                SET board_count = 1
                FROM users u, gatherings g
                WHERE gm.user_id = u.id
                  AND gm.gathering_id = g.id
                  AND u.has_board
                  AND g.status IN ('open', 'gathered');");

            migrationBuilder.DropColumn(
                name: "has_board",
                table: "users");

            migrationBuilder.AddCheckConstraint(
                name: "ck_join_request_board_count",
                table: "join_requests",
                sql: "board_count >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_member_board_count",
                table: "gathering_members",
                sql: "board_count >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_join_request_board_count",
                table: "join_requests");

            migrationBuilder.DropCheckConstraint(
                name: "ck_member_board_count",
                table: "gathering_members");

            migrationBuilder.DropColumn(
                name: "board_count",
                table: "join_requests");

            migrationBuilder.DropColumn(
                name: "board_count",
                table: "gathering_members");

            migrationBuilder.AddColumn<bool>(
                name: "has_board",
                table: "users",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }
    }
}
