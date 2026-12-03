using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Distributish.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddReleaseHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReleaseHistory",
                columns: table => new
                {
                    ReleaseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AppId = table.Column<string>(type: "TEXT", nullable: false),
                    ChannelId = table.Column<string>(type: "TEXT", nullable: false),
                    Platform = table.Column<string>(type: "TEXT", nullable: false),
                    Architecture = table.Column<string>(type: "TEXT", nullable: false),
                    DisplayVersion = table.Column<string>(type: "TEXT", nullable: false),
                    Build = table.Column<long>(type: "INTEGER", nullable: false),
                    ResourceVersion = table.Column<long>(type: "INTEGER", nullable: true),
                    RuntimeVersion = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    DeletedBuild = table.Column<long>(type: "INTEGER", nullable: true),
                    ChangedUtcTicks = table.Column<long>(type: "INTEGER", nullable: false),
                    ExpiresUtcTicks = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReleaseHistory", x => x.ReleaseId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseHistory_AppId_ExpiresUtcTicks",
                table: "ReleaseHistory",
                columns: new[] { "AppId", "ExpiresUtcTicks" });

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseHistory_ExpiresUtcTicks",
                table: "ReleaseHistory",
                column: "ExpiresUtcTicks");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReleaseHistory");
        }
    }
}
