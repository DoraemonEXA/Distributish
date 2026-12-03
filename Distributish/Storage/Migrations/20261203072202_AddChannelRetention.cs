using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Distributish.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddChannelRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "PublicationOrder",
                table: "Releases",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PublishedInstallerTargets",
                columns: table => new
                {
                    AppId = table.Column<string>(type: "TEXT", nullable: false),
                    ChannelId = table.Column<string>(type: "TEXT", nullable: false),
                    Platform = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Architecture = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    HighestBuild = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PublishedInstallerTargets", x => new { x.AppId, x.ChannelId, x.Platform, x.Architecture });
                    table.ForeignKey(
                        name: "FK_PublishedInstallerTargets_Channels_AppId_ChannelId",
                        columns: x => new { x.AppId, x.ChannelId },
                        principalTable: "Channels",
                        principalColumns: new[] { "AppId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            // M3 stored UTC publication times. Use the immutable ID to break historical ties.
            migrationBuilder.Sql("""
                INSERT INTO PublishedInstallerTargets (AppId, ChannelId, Platform, Architecture, HighestBuild)
                SELECT AppId, ChannelId, Platform, Architecture, MAX(Build)
                FROM Releases
                WHERE PublishedAtUtc IS NOT NULL AND IsDiscarded = 0
                GROUP BY AppId, ChannelId, Platform, Architecture;

                WITH ranked AS MATERIALIZED (
                    SELECT Id,
                        ROW_NUMBER() OVER (
                            PARTITION BY AppId, ChannelId ORDER BY PublishedAtUtc, Id
                        ) AS Position,
                        COUNT(*) OVER (PARTITION BY AppId, ChannelId) AS Total
                    FROM Releases
                    WHERE PublishedAtUtc IS NOT NULL AND IsDiscarded = 0
                )
                UPDATE Releases
                SET PublicationOrder = ranked.Position, IsDiscarded = ranked.Position <= ranked.Total - 5
                FROM ranked
                WHERE Releases.Id = ranked.Id;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Releases_AppId_ChannelId_PublicationOrder",
                table: "Releases",
                columns: new[] { "AppId", "ChannelId", "PublicationOrder" },
                unique: true,
                filter: "\"PublicationOrder\" IS NOT NULL AND NOT \"IsDiscarded\"");

            migrationBuilder.CreateIndex(
                name: "IX_Releases_IsDiscarded_Id",
                table: "Releases",
                columns: new[] { "IsDiscarded", "Id" },
                filter: "\"PublishedAtUtc\" IS NOT NULL AND \"IsDiscarded\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PublishedInstallerTargets");

            migrationBuilder.DropIndex(
                name: "IX_Releases_AppId_ChannelId_PublicationOrder",
                table: "Releases");

            migrationBuilder.DropIndex(
                name: "IX_Releases_IsDiscarded_Id",
                table: "Releases");

            migrationBuilder.DropColumn(
                name: "PublicationOrder",
                table: "Releases");
        }
    }
}
