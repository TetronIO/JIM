using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class AddExecutionItemInformationMessage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InformationMessage",
                table: "ActivityRunProfileExecutionItems",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InformationMessageDetailJson",
                table: "ActivityRunProfileExecutionItems",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InformationMessage",
                table: "ActivityRunProfileExecutionItems");

            migrationBuilder.DropColumn(
                name: "InformationMessageDetailJson",
                table: "ActivityRunProfileExecutionItems");
        }
    }
}
