using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261231000100_AddBillingWriteClaims")]
public class AddBillingWriteClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable("BillingWriteClaims", columns: table => new
        {
            Id = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
            Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
            ProviderId = table.Column<int>(type: "int", nullable: true)
        }, constraints: table => table.PrimaryKey("PK_BillingWriteClaims", x => x.Id));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("BillingWriteClaims");
}
