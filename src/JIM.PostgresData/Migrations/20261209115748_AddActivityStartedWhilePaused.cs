using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class AddActivityStartedWhilePaused : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "StartedWhilePausedActivityId",
                table: "Activities",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StartedWhilePausedBy",
                table: "Activities",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StartedWhilePausedReason",
                table: "Activities",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StartedWhilePausedActivityId",
                table: "Activities");

            migrationBuilder.DropColumn(
                name: "StartedWhilePausedBy",
                table: "Activities");

            migrationBuilder.DropColumn(
                name: "StartedWhilePausedReason",
                table: "Activities");
        }
    }
}
