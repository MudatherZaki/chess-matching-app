using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChessApp.Backend.Migrations
{
    /// <inheritdoc />
    public partial class RemoveBeaconPlaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
        }
    }
}
