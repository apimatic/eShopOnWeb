using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBillingClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BillingClaims",
                columns: table => new
                {
                    SiteId = table.Column<int>(type: "int", nullable: false),
                    Reference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    CustomerReference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    ProductHandle = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    FamilyHandle = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CustomerId = table.Column<int>(type: "int", nullable: true),
                    ProviderId = table.Column<int>(type: "int", nullable: true),
                    CheckAfter = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Checks = table.Column<int>(type: "int", nullable: false),
                    Version = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingClaims", x => new { x.SiteId, x.Reference });
                });

            migrationBuilder.CreateIndex(
                name: "IX_BillingClaims_ProviderId_CheckAfter",
                table: "BillingClaims",
                columns: new[] { "ProviderId", "CheckAfter" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BillingClaims");
        }
    }
}
