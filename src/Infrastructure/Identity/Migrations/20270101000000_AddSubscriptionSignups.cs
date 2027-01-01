using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20270101000000_AddSubscriptionSignups")]
public class AddSubscriptionSignups : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("SubscriptionSignups", table => new
        {
            SiteId = table.Column<long>(type: "bigint", nullable: false),
            UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
            ProductHandle = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
            Token = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
            CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_SubscriptionSignups", x => new { x.SiteId, x.UserId, x.ProductHandle }));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionSignups");
}
