using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Distributish.Storage.Migrations;

public partial class AddArtifactInspection : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "InspectionJson",
            table: "Artifacts",
            type: "TEXT",
            maxLength: 16000,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ReleaseDisplayVersion",
            table: "UploadSessions",
            type: "TEXT",
            maxLength: 100,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "InspectionJson", table: "Artifacts");
        migrationBuilder.DropColumn(name: "ReleaseDisplayVersion", table: "UploadSessions");
    }
}
