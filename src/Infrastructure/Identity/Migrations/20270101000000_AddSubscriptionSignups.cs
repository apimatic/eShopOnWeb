using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20270101000000_AddSubscriptionSignups")]
public partial class AddSubscriptionSignups : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SubscriptionSignups",
            columns: table => new
            {
                Id = table.Column<string>(type: "nvarchar(450)", nullable: false),
                UserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Reference = table.Column<string>(type: "nvarchar(max)", nullable: false),
                UniquenessToken = table.Column<string>(type: "nvarchar(max)", nullable: false),
                SubscriptionId = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_SubscriptionSignups", x => x.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable(name: "SubscriptionSignups");
}
