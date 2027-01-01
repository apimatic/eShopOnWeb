using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20270101000000_SubscriptionEnrollments")]
public partial class SubscriptionEnrollments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SubscriptionEnrollments",
            columns: table => new
            {
                Scope = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                UniquenessToken = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_SubscriptionEnrollments", x => new { x.Scope, x.UserId, x.ProductHandle }));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionEnrollments");
}
