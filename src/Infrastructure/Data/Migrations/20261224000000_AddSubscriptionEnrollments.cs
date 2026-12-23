using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Data;

#nullable disable
namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

[DbContext(typeof(CatalogContext))]
[Migration("20261224000000_AddSubscriptionEnrollments")]
public class AddSubscriptionEnrollments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SubscriptionEnrollments",
            columns: table => new
            {
                Id = table.Column<int>(type: "int", nullable: false).Annotation("SqlServer:Identity", "1, 1"),
                Site = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                Family = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                SubscriptionId = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_SubscriptionEnrollments", x => x.Id));
        migrationBuilder.CreateIndex("IX_SubscriptionEnrollments_Reference", "SubscriptionEnrollments", "Reference", unique: true);
        migrationBuilder.CreateIndex("IX_SubscriptionEnrollments_Site_Family_UserId_ProductHandle", "SubscriptionEnrollments", new[] { "Site", "Family", "UserId", "ProductHandle" }, unique: true);
    }
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionEnrollments");
}
