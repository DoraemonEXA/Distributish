using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Distributish.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddStorefrontVisibility : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsPublicInStore",
                table: "Apps",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Apps created before this setting followed the public storefront rules.
            migrationBuilder.Sql("UPDATE Apps SET IsPublicInStore = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsPublicInStore",
                table: "Apps");
        }
    }
}
