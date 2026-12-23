using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261224000000_AddBillingClaims")]
public sealed class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BillingClaims",
            columns: table => new
            {
                Reference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                SiteKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                CustomerId = table.Column<int>(type: "int", nullable: true),
                NextCheckAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ProviderId = table.Column<int>(type: "int", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_BillingClaims", x => x.Reference));

        migrationBuilder.CreateIndex(
            name: "IX_BillingClaims_SiteKey_NextCheckAt",
            table: "BillingClaims",
            columns: new[] { "SiteKey", "NextCheckAt" },
            filter: "[ProviderId] IS NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "BillingClaims");
    }
}
