using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Distributish.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddReleaseStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StorageDestinations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    Endpoint = table.Column<string>(type: "TEXT", nullable: false),
                    Bucket = table.Column<string>(type: "TEXT", nullable: false),
                    Region = table.Column<string>(type: "TEXT", nullable: false),
                    PathStyle = table.Column<bool>(type: "INTEGER", nullable: false),
                    Active = table.Column<bool>(type: "INTEGER", nullable: false),
                    ProtectedCredentials = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StorageDestinations", x => x.Id);
                });

            // Adding a nullable reference inline avoids rebuilding both upload history tables.
            migrationBuilder.Sql("""
                ALTER TABLE UploadSessions ADD COLUMN DestinationId TEXT REFERENCES StorageDestinations(Id) ON DELETE RESTRICT;
                ALTER TABLE Artifacts ADD COLUMN DestinationId TEXT REFERENCES StorageDestinations(Id) ON DELETE RESTRICT;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_UploadSessions_DestinationId",
                table: "UploadSessions",
                column: "DestinationId");

            migrationBuilder.CreateIndex(
                name: "IX_Artifacts_DestinationId",
                table: "Artifacts",
                column: "DestinationId");

            migrationBuilder.CreateIndex(
                name: "IX_StorageDestinations_Active",
                table: "StorageDestinations",
                column: "Active",
                unique: true,
                filter: "\"Active\" = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UploadSessions_DestinationId",
                table: "UploadSessions");

            migrationBuilder.DropIndex(
                name: "IX_Artifacts_DestinationId",
                table: "Artifacts");

            migrationBuilder.Sql("""
                ALTER TABLE UploadSessions DROP COLUMN DestinationId;
                ALTER TABLE Artifacts DROP COLUMN DestinationId;
                """);

            migrationBuilder.DropTable(name: "StorageDestinations");
        }
    }
}
