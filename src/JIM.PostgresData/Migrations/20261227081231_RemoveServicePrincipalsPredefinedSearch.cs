using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <summary>
    /// Removes the built-in Service Principals Predefined Search, which the Workload Metaverse Object Type replaces (#3350).
    /// Seeding no longer creates it, and an administrator cannot delete a built-in search, so existing deployments lose it
    /// here. Its attributes, criteria groups and criteria go with it by cascade; the Users it found are not touched. A
    /// search that is not built in is an administrator's own, and stays whatever its URI.
    /// </summary>
    public partial class RemoveServicePrincipalsPredefinedSearch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE FROM "PredefinedSearches" WHERE "BuiltIn" AND "Uri" = 'service-principals';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: a version of JIM that has this search creates it at startup when it is missing.
        }
    }
}
