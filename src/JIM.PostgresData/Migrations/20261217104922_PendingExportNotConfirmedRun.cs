using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class PendingExportNotConfirmedRun : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastNotConfirmedAt",
                table: "PendingExports",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NotConfirmedCount",
                table: "PendingExports",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "NotConfirmedSince",
                table: "PendingExports",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PendingExportAttributeValueChanges_PendingExportId_ExportedNotConfirmed",
                table: "PendingExportAttributeValueChanges",
                column: "PendingExportId",
                filter: "\"Status\" = 2");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PendingExportAttributeValueChanges_PendingExportId_ExportedNotConfirmed",
                table: "PendingExportAttributeValueChanges");

            migrationBuilder.DropColumn(
                name: "LastNotConfirmedAt",
                table: "PendingExports");

            migrationBuilder.DropColumn(
                name: "NotConfirmedCount",
                table: "PendingExports");

            migrationBuilder.DropColumn(
                name: "NotConfirmedSince",
                table: "PendingExports");
        }
    }
}
