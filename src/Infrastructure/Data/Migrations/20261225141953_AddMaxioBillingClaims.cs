using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

public partial class AddMaxioBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MaxioCustomerClaims",
            columns: table => new
            {
                UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(96)", maxLength: 96, nullable: false),
                MaxioCustomerId = table.Column<int>(type: "int", nullable: true),
                State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_MaxioCustomerClaims", claim => claim.UserId));

        migrationBuilder.CreateTable(
            name: "MaxioSubscriptionClaims",
            columns: table => new
            {
                UserId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                IdempotencyKeyHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(96)", maxLength: 96, nullable: false),
                MaxioSubscriptionId = table.Column<int>(type: "int", nullable: true),
                State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table => table.PrimaryKey(
                "PK_MaxioSubscriptionClaims",
                claim => new { claim.UserId, claim.IdempotencyKeyHash }));

        migrationBuilder.CreateIndex(
            name: "IX_MaxioCustomerClaims_Reference",
            table: "MaxioCustomerClaims",
            column: "Reference",
            unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_MaxioCustomerClaims_State",
            table: "MaxioCustomerClaims",
            column: "State");
        migrationBuilder.CreateIndex(
            name: "IX_MaxioSubscriptionClaims_Reference",
            table: "MaxioSubscriptionClaims",
            column: "Reference",
            unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_MaxioSubscriptionClaims_State",
            table: "MaxioSubscriptionClaims",
            column: "State");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "MaxioCustomerClaims");
        migrationBuilder.DropTable(name: "MaxioSubscriptionClaims");
    }
}
