using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class ConfigurationChangePreviewSyncRule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SyncRuleId",
                table: "ConfigurationChangePreviewGroups",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SyncRuleName",
                table: "ConfigurationChangePreviewGroups",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SyncRuleId",
                table: "ConfigurationChangePreviewDeltas",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SyncRuleName",
                table: "ConfigurationChangePreviewDeltas",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SyncRuleId",
                table: "ConfigurationChangePreviewGroups");

            migrationBuilder.DropColumn(
                name: "SyncRuleName",
                table: "ConfigurationChangePreviewGroups");

            migrationBuilder.DropColumn(
                name: "SyncRuleId",
                table: "ConfigurationChangePreviewDeltas");

            migrationBuilder.DropColumn(
                name: "SyncRuleName",
                table: "ConfigurationChangePreviewDeltas");
        }
    }
}
