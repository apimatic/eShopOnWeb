using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261231000000_AddBillingWriteClaims")]
public partial class AddBillingWriteClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BillingWriteClaims",
            columns: table => new
            {
                Key = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                Completed = table.Column<bool>(type: "bit", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_BillingWriteClaims", x => x.Key));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "BillingWriteClaims");
}
