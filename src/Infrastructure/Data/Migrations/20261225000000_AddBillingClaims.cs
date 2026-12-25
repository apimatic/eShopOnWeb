using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

[DbContext(typeof(CatalogContext))]
[Migration("20261225000000_AddBillingClaims")]
public class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable(
        name: "BillingClaims",
        columns: table => new
        {
            Key = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
            Reference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
            ResolvedAt = table.Column<System.DateTimeOffset>(type: "datetimeoffset", nullable: true),
            CheckedAt = table.Column<System.DateTimeOffset>(type: "datetimeoffset", nullable: true)
        },
        constraints: table => table.PrimaryKey("PK_BillingClaims", x => x.Key));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("BillingClaims");
}
