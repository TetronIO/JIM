using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class ConnectedSystemObjectSharedMatchRecord : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SharedMatchMetaverseObjectId",
                table: "ConnectedSystemObjects",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConnectedSystemObjects_ConnectedSystemId_SharedMatchMetaverseObjectId",
                table: "ConnectedSystemObjects",
                columns: new[] { "ConnectedSystemId", "SharedMatchMetaverseObjectId" },
                filter: "\"SharedMatchMetaverseObjectId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ConnectedSystemObjects_ConnectedSystemId_SharedMatchMetaverseObjectId",
                table: "ConnectedSystemObjects");

            migrationBuilder.DropColumn(
                name: "SharedMatchMetaverseObjectId",
                table: "ConnectedSystemObjects");
        }
    }
}
