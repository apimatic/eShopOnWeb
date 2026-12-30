using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261230120000_AddMaxioBillingClaims")]
public partial class AddMaxioBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MaxioCustomerLinks",
            columns: table => new
            {
                UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                CustomerId = table.Column<int>(type: "int", nullable: true),
                State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaxioCustomerLinks", x => x.UserId);
            });

        migrationBuilder.CreateTable(
            name: "MaxioSubscriptionClaims",
            columns: table => new
            {
                UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                CustomerId = table.Column<int>(type: "int", nullable: true),
                SubscriptionId = table.Column<int>(type: "int", nullable: true),
                ProviderState = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                PriceInCents = table.Column<long>(type: "bigint", nullable: true),
                Currency = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: true),
                CurrentPeriodEndsAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                NextAssessmentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaxioSubscriptionClaims", x => new { x.UserId, x.ProductHandle });
            });

        migrationBuilder.CreateIndex(
            name: "IX_MaxioSubscriptionClaims_Reference",
            table: "MaxioSubscriptionClaims",
            column: "Reference",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "MaxioSubscriptionClaims");
        migrationBuilder.DropTable(name: "MaxioCustomerLinks");
    }
}
