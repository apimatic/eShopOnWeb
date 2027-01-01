using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20270101000000_SubscriptionEnrollments")]
public class SubscriptionEnrollments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SubscriptionEnrollments",
            columns: table => new
            {
                Site = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                UserId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                UniquenessToken = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                SubscriptionId = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_SubscriptionEnrollments", x => new { x.Site, x.UserId, x.ProductHandle }));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionEnrollments");
}
