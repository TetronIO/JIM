using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class AddPredefinedSearchUniqueUri : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A Predefined Search's URI is how it is run, so it is unique, ignoring case (#3401). EF Core cannot model an
            // expression index. Existing rows are deliberately not de-duplicated: only built-in searches, whose URIs are
            // distinct, could be written before this, so a duplicate means hand-edited data and index creation fails
            // loudly rather than renaming something an integration runs by.
            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX "IX_PredefinedSearches_LowerUri" ON "PredefinedSearches" (lower("Uri"));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS "IX_PredefinedSearches_LowerUri";
                """);
        }
    }
}
