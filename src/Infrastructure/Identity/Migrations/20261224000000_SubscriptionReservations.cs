using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261224000000_SubscriptionReservations")]
public class SubscriptionReservations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable("SubscriptionReservations", table => new
        {
            Id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
        }, constraints: table => table.PrimaryKey("PK_SubscriptionReservations", x => x.Id));

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("SubscriptionReservations");
}
