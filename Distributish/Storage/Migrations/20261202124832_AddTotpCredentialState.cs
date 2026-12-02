using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Distributish.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddTotpCredentialState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TotpCredentialState",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    CredentialFingerprint = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Generation = table.Column<Guid>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TotpCredentialState", x => x.Id);
                    table.CheckConstraint("CK_TotpCredentialState_Singleton", "\"Id\" = 1");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TotpCredentialState");
        }
    }
}
