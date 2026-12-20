using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class ServiceHeartbeatFipsMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FipsMode",
                table: "ServiceHeartbeats",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "FipsProviderVersion",
                table: "ServiceHeartbeats",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FipsMode",
                table: "ServiceHeartbeats");

            migrationBuilder.DropColumn(
                name: "FipsProviderVersion",
                table: "ServiceHeartbeats");
        }
    }
}
