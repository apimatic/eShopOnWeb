using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261224000000_AddSubscriptionEnrollments")]
public class AddSubscriptionEnrollments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("SubscriptionEnrollments", table => new
        {
            Id = table.Column<int>(type: "int", nullable: false).Annotation("SqlServer:Identity", "1, 1"),
            UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
            ProductHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
            Reference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false)
        }, constraints: table => table.PrimaryKey("PK_SubscriptionEnrollments", x => x.Id));
        migrationBuilder.CreateIndex("IX_SubscriptionEnrollments_UserId_ProductHandle", "SubscriptionEnrollments", new[] { "UserId", "ProductHandle" }, unique: true);
        migrationBuilder.CreateIndex("IX_SubscriptionEnrollments_Reference", "SubscriptionEnrollments", "Reference", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionEnrollments");
}
