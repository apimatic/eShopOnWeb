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
                    Reference = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false),
                    SiteKey = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    OwnerKey = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false),
                    PlanHandle = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    CustomerId = table.Column<int>(type: "int", nullable: true),
                    ProviderId = table.Column<int>(type: "int", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    NextCheckAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingClaims", x => x.Reference);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BillingClaims_SiteKey_OwnerKey",
                table: "BillingClaims",
                columns: new[] { "SiteKey", "OwnerKey" });

            migrationBuilder.CreateIndex(
                name: "IX_BillingClaims_SiteKey_ProviderId_NextCheckAt",
                table: "BillingClaims",
                columns: new[] { "SiteKey", "ProviderId", "NextCheckAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BillingClaims");
        }
    }
}
