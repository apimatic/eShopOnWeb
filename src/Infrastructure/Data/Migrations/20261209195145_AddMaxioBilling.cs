using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMaxioBilling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {





            migrationBuilder.CreateTable(
                name: "MaxioBrandFamilies",
                columns: table => new
                {
                    CatalogBrandId = table.Column<int>(type: "int", nullable: false),
                    ProductFamilyId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioBrandFamilies", x => x.CatalogBrandId);
                });

            migrationBuilder.CreateTable(
                name: "MaxioCurrencyPriceClaims",
                columns: table => new
                {
                    ProductId = table.Column<int>(type: "int", nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioCurrencyPriceClaims", x => new { x.ProductId, x.Currency });
                });

            migrationBuilder.CreateTable(
                name: "MaxioCustomerLinks",
                columns: table => new
                {
                    BuyerId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    MaxioCustomerId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioCustomerLinks", x => x.BuyerId);
                });

            migrationBuilder.CreateTable(
                name: "MaxioPlanClaims",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    CatalogBrandId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioPlanClaims", x => x.Handle);
                });

            migrationBuilder.CreateTable(
                name: "MaxioSubscriptionLinks",
                columns: table => new
                {
                    BuyerId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    PlanHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ClaimReference = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MaxioSubscriptionId = table.Column<int>(type: "int", nullable: true),
                    MaxioCustomerId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioSubscriptionLinks", x => new { x.BuyerId, x.PlanHandle });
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
                name: "MaxioBrandFamilies");

            migrationBuilder.DropTable(
                name: "MaxioCurrencyPriceClaims");

            migrationBuilder.DropTable(
                name: "MaxioCustomerLinks");

            migrationBuilder.DropTable(
                name: "MaxioPlanClaims");

            migrationBuilder.DropTable(
                name: "MaxioSubscriptionLinks");




        }
    }
}
