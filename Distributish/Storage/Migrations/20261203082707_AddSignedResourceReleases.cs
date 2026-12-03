using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Distributish.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddSignedResourceReleases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Releases_AppId_ChannelId_Platform_Architecture_Build",
                table: "Releases");

            migrationBuilder.AddColumn<string>(
                name: "PatchFormat",
                table: "UploadSessions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PatchSourceSha256",
                table: "UploadSessions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PatchSourceVersion",
                table: "UploadSessions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ManifestKey",
                table: "Releases",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ResourceVersion",
                table: "Releases",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RuntimeVersion",
                table: "Releases",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CompatibleInstallers",
                columns: table => new
                {
                    ResourceReleaseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    InstallerReleaseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Build = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CompatibleInstallers", x => new { x.ResourceReleaseId, x.InstallerReleaseId });
                    table.ForeignKey(
                        name: "FK_CompatibleInstallers_Releases_ResourceReleaseId",
                        column: x => x.ResourceReleaseId,
                        principalTable: "Releases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ResourcePatches",
                columns: table => new
                {
                    ReleaseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    SourceSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    Format = table.Column<string>(type: "TEXT", nullable: false),
                    ArtifactId = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ResourcePatches", x => new { x.ReleaseId, x.SourceVersion, x.SourceSha256, x.Format });
                    table.ForeignKey(
                        name: "FK_ResourcePatches_Releases_ReleaseId",
                        column: x => x.ReleaseId,
                        principalTable: "Releases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ResourceWatermarks",
                columns: table => new
                {
                    InstallerReleaseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RuntimeVersion = table.Column<string>(type: "TEXT", nullable: false),
                    HighestVersion = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ResourceWatermarks", x => new { x.InstallerReleaseId, x.RuntimeVersion });
                });

            migrationBuilder.CreateIndex(
                name: "IX_Releases_AppId_ChannelId_Platform_Architecture_Build",
                table: "Releases",
                columns: new[] { "AppId", "ChannelId", "Platform", "Architecture", "Build" },
                unique: true,
                filter: "\"IsDiscarded\" = 0 AND \"ResourceVersion\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ResourcePatches_ArtifactId",
                table: "ResourcePatches",
                column: "ArtifactId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CompatibleInstallers");

            migrationBuilder.DropTable(
                name: "ResourcePatches");

            migrationBuilder.DropTable(
                name: "ResourceWatermarks");

            migrationBuilder.DropIndex(
                name: "IX_Releases_AppId_ChannelId_Platform_Architecture_Build",
                table: "Releases");

            migrationBuilder.DropColumn(
                name: "PatchFormat",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "PatchSourceSha256",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "PatchSourceVersion",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "ManifestKey",
                table: "Releases");

            migrationBuilder.DropColumn(
                name: "ResourceVersion",
                table: "Releases");

            migrationBuilder.DropColumn(
                name: "RuntimeVersion",
                table: "Releases");

            migrationBuilder.CreateIndex(
                name: "IX_Releases_AppId_ChannelId_Platform_Architecture_Build",
                table: "Releases",
                columns: new[] { "AppId", "ChannelId", "Platform", "Architecture", "Build" },
                unique: true,
                filter: "\"IsDiscarded\" = 0");
        }
    }
}
