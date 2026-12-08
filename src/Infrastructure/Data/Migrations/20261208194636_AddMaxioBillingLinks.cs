using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMaxioBillingLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MaxioCustomerLinks",
                columns: table => new
                {
                    BuyerId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    MaxioCustomerId = table.Column<int>(type: "int", nullable: true),
                    ClaimedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioCustomerLinks", x => x.BuyerId);
                });

            migrationBuilder.CreateTable(
                name: "MaxioSubscriptionLinks",
                columns: table => new
                {
                    BuyerId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    PlanHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Reference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    MaxioSubscriptionId = table.Column<int>(type: "int", nullable: true),
                    ClaimedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioSubscriptionLinks", x => new { x.BuyerId, x.PlanHandle });
                });

            migrationBuilder.CreateTable(
                name: "PlanBrandLinks",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    CatalogBrandId = table.Column<int>(type: "int", nullable: false),
                    MaxioProductId = table.Column<int>(type: "int", nullable: true),
                    ClaimedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanBrandLinks", x => x.Handle);
                });

            migrationBuilder.CreateTable(
                name: "PlanCurrencyPriceLinks",
                columns: table => new
                {
                    MaxioProductId = table.Column<int>(type: "int", nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    ClaimedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanCurrencyPriceLinks", x => new { x.MaxioProductId, x.Currency });
                });

            migrationBuilder.CreateIndex(
                name: "IX_MaxioSubscriptionLinks_MaxioSubscriptionId",
                table: "MaxioSubscriptionLinks",
                column: "MaxioSubscriptionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MaxioCustomerLinks");

            migrationBuilder.DropTable(
                name: "MaxioSubscriptionLinks");

            migrationBuilder.DropTable(
                name: "PlanBrandLinks");

            migrationBuilder.DropTable(
                name: "PlanCurrencyPriceLinks");
        }
    }
}
