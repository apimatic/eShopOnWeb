using System;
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
                UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_SubscriptionEnrollments", x => new { x.UserId, x.ProductHandle }));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionEnrollments");
}
