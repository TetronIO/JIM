using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class AddPredefinedSearchDefaultPerObjectType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_PredefinedSearches_DefaultPerObjectType",
                table: "PredefinedSearches",
                column: "MetaverseObjectTypeId",
                unique: true,
                filter: "\"IsDefaultForMetaverseObjectType\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PredefinedSearches_DefaultPerObjectType",
                table: "PredefinedSearches");
        }
    }
}
