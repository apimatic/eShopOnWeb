using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

[DbContext(typeof(CatalogContext))]
[Migration("20261228000000_AddBillingClaims")]
public partial class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BillingClaims",
            columns: table => new
            {
                Id = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                ProviderId = table.Column<int>(type: "int", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_BillingClaims", x => x.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "BillingClaims");
}
