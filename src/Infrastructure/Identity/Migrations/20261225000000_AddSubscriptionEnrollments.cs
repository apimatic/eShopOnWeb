using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261225000000_AddSubscriptionEnrollments")]
public partial class AddSubscriptionEnrollments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("SubscriptionEnrollments", table => new
        {
            Key = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
            Reference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false)
        }, constraints: table => table.PrimaryKey("PK_SubscriptionEnrollments", x => x.Key));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionEnrollments");
}
