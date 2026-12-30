using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

[DbContext(typeof(CatalogContext))]
[Migration("20261231000000_AddBillingClaims")]
public class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("BillingClaims", table => new
        {
            Id = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
            Reference = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
            ProviderId = table.Column<int>(type: "int", nullable: true)
        }, constraints: table => table.PrimaryKey("PK_BillingClaims", x => x.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("BillingClaims");
}
