using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261225000000_AddBillingClaims")]
public class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("BillingClaims", table => new
        {
            Id = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
            UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
            Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
            Reference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
            ProductHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
            ProviderId = table.Column<int>(type: "int", nullable: true),
            Complete = table.Column<bool>(type: "bit", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_BillingClaims", x => x.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("BillingClaims");
}
