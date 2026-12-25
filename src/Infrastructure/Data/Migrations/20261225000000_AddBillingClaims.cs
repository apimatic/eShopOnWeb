using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

[DbContext(typeof(CatalogContext))]
[Migration("20261225000000_AddBillingClaims")]
public class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "BillingClaims",
        columns: table => new
        {
            Key = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
            Reference = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
            ProviderId = table.Column<int>(type: "int", nullable: true),
            PlanHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
        },
        constraints: table => table.PrimaryKey("PK_BillingClaims", x => x.Key));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("BillingClaims");
}
