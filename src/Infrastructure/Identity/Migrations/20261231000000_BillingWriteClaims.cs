using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261231000000_BillingWriteClaims")]
public class BillingWriteClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "BillingWriteClaims",
        columns: table => new { Key = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false) },
        constraints: table => table.PrimaryKey("PK_BillingWriteClaims", x => x.Key));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("BillingWriteClaims");
}
