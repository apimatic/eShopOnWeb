using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[DbContext(typeof(BillingContext))]
[Migration("202612250001_CreateBillingAttempts")]
public sealed class BillingMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("CustomerAttempts", table => new
        {
            UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
            Reference = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false)
        }, constraints: table => table.PrimaryKey("PK_CustomerAttempts", x => x.UserId));
        migrationBuilder.CreateTable("SubscriptionAttempts", table => new
        {
            UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
            ProductHandle = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
            Reference = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false)
        }, constraints: table => table.PrimaryKey("PK_SubscriptionAttempts", x => new { x.UserId, x.ProductHandle }));
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("SubscriptionAttempts");
        migrationBuilder.DropTable("CustomerAttempts");
    }
}
