using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <summary>
    /// Lets a Predefined Search set what it opens sorted by (#3402), and sorts the built-in joiner and leaver searches.
    /// </summary>
    public partial class AddPredefinedSearchDefaultSort : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DefaultSortAttributeId",
                table: "PredefinedSearches",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DefaultSortDescending",
                table: "PredefinedSearches",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "DefaultSortProperty",
                table: "PredefinedSearches",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PredefinedSearches_DefaultSortAttributeId",
                table: "PredefinedSearches",
                column: "DefaultSortAttributeId");

            migrationBuilder.AddForeignKey(
                name: "FK_PredefinedSearches_MetaverseAttributes_DefaultSortAttribute~",
                table: "PredefinedSearches",
                column: "DefaultSortAttributeId",
                principalTable: "MetaverseAttributes",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // The built-in joiner and leaver searches of an existing deployment open sorted by their date, as those of a
            // new one do. This runs once, so it cannot replace a sort an administrator chooses afterwards.
            migrationBuilder.Sql("""
                UPDATE "PredefinedSearches" AS search
                SET "DefaultSortAttributeId" = attribute."Id", "DefaultSortDescending" = builtin.descending
                FROM (VALUES
                        ('joining-soon', 'Employee Start Date', false),
                        ('leaving-soon', 'Employee End Date', false),
                        ('left-but-still-enabled', 'Employee End Date', false),
                        ('have-left', 'Employee End Date', true)
                    ) AS builtin(uri, attribute_name, descending)
                INNER JOIN "MetaverseAttributes" AS attribute ON attribute."Name" = builtin.attribute_name AND attribute."BuiltIn"
                WHERE search."BuiltIn" AND search."Uri" = builtin.uri
                    AND EXISTS (
                        SELECT 1 FROM "PredefinedSearchAttributes" AS result_column
                        WHERE result_column."PredefinedSearchId" = search."Id" AND result_column."MetaverseAttributeId" = attribute."Id");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PredefinedSearches_MetaverseAttributes_DefaultSortAttribute~",
                table: "PredefinedSearches");

            migrationBuilder.DropIndex(
                name: "IX_PredefinedSearches_DefaultSortAttributeId",
                table: "PredefinedSearches");

            migrationBuilder.DropColumn(
                name: "DefaultSortAttributeId",
                table: "PredefinedSearches");

            migrationBuilder.DropColumn(
                name: "DefaultSortDescending",
                table: "PredefinedSearches");

            migrationBuilder.DropColumn(
                name: "DefaultSortProperty",
                table: "PredefinedSearches");
        }
    }
}
