using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

[DbContext(typeof(CatalogContext))]
[Migration("20261225000000_AddBillingClaims")]
public partial class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BillingClaims",
            columns: table => new
            {
                UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                Kind = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false, collation: "Latin1_General_100_BIN2"),
                ProductHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false, collation: "Latin1_General_100_BIN2"),
                Reference = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                ProviderId = table.Column<int>(type: "int", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LeaseToken = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_BillingClaims", x => new { x.UserId, x.Kind, x.ProductHandle }));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "BillingClaims");
}
