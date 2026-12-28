using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class AddPredefinedSearchCriterionObjectProperty : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "MetaverseAttributeId",
                table: "PredefinedSearchCriteria",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AddColumn<int>(
                name: "ObjectProperty",
                table: "PredefinedSearchCriteria",
                type: "integer",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PredefinedSearchCriteria_OneAttributeOrDate",
                table: "PredefinedSearchCriteria",
                sql: "(\"MetaverseAttributeId\" IS NOT NULL)::int + (\"ObjectProperty\" IS NOT NULL)::int = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PredefinedSearchCriteria_OneAttributeOrDate",
                table: "PredefinedSearchCriteria");

            // The older schema cannot hold a criterion on an object date, so rolling back discards those criteria.
            migrationBuilder.Sql("""DELETE FROM "PredefinedSearchCriteria" WHERE "ObjectProperty" IS NOT NULL;""");

            migrationBuilder.DropColumn(
                name: "ObjectProperty",
                table: "PredefinedSearchCriteria");

            migrationBuilder.AlterColumn<int>(
                name: "MetaverseAttributeId",
                table: "PredefinedSearchCriteria",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);
        }
    }
}
