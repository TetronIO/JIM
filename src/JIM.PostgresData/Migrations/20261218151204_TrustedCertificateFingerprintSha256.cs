using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <inheritdoc />
    public partial class TrustedCertificateFingerprintSha256 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FingerprintSha256",
                table: "TrustedCertificates",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrustedCertificates_FingerprintSha256",
                table: "TrustedCertificates",
                column: "FingerprintSha256",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TrustedCertificates_FingerprintSha256",
                table: "TrustedCertificates");

            migrationBuilder.DropColumn(
                name: "FingerprintSha256",
                table: "TrustedCertificates");
        }
    }
}
