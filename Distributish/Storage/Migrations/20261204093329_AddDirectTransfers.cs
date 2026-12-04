using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Distributish.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddDirectTransfers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MultipartId",
                table: "UploadSessions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SealedETag",
                table: "UploadSessions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DirectDownloads",
                table: "StorageDestinations",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DirectUploads",
                table: "StorageDestinations",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MultipartId",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "SealedETag",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "DirectDownloads",
                table: "StorageDestinations");

            migrationBuilder.DropColumn(
                name: "DirectUploads",
                table: "StorageDestinations");
        }
    }
}
