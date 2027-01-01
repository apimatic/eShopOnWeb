using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20270101000000_AddSubscriptionEnrollments")]
public class AddSubscriptionEnrollments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SubscriptionEnrollments",
            columns: table => new
            {
                Key = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                Site = table.Column<string>(type: "nvarchar(2048)", maxLength: 2048, nullable: false),
                CreatedAtUtc = table.Column<System.DateTime>(type: "datetime2", nullable: false),
                SubscriptionId = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_SubscriptionEnrollments", x => x.Key));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionEnrollments");
}
