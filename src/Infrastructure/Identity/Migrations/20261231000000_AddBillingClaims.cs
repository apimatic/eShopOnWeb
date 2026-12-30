using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261231000000_AddBillingClaims")]
public partial class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "BillingClaims",
        columns: table => new
        {
            Key = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
            ProviderId = table.Column<int>(type: "int", nullable: true)
        },
        constraints: table => table.PrimaryKey("PK_BillingClaims", x => x.Key));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "BillingClaims");
}
