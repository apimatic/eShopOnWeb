using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

[DbContext(typeof(CatalogContext))]
[Migration("20261225000000_SubscriptionAttempts")]
public class SubscriptionAttempts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("SubscriptionAttempts", table => new
        {
            Reference = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
            UserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
            SiteId = table.Column<long>(type: "bigint", nullable: false),
            ProductFamilyHandle = table.Column<string>(type: "nvarchar(max)", nullable: false),
            PlanHandle = table.Column<string>(type: "nvarchar(max)", nullable: false),
            CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_SubscriptionAttempts", x => x.Reference));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("SubscriptionAttempts");
}
