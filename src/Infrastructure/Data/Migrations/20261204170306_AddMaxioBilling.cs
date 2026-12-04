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
                name: "MaxioFamilyClaims",
                columns: table => new
                {
                    Key = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    MaxioProductFamilyId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioFamilyClaims", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "MaxioPlans",
                columns: table => new
                {
                    Handle = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    BrandId = table.Column<int>(type: "int", nullable: false),
                    BrandName = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    PriceInCents = table.Column<long>(type: "bigint", nullable: false),
                    MaxioProductId = table.Column<int>(type: "int", nullable: true),
                    DefaultPricePointId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioPlans", x => x.Handle);
                });

            migrationBuilder.CreateTable(
                name: "MaxioShopperCustomers",
                columns: table => new
                {
                    Shopper = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    MaxioCustomerId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioShopperCustomers", x => x.Shopper);
                });

            migrationBuilder.CreateTable(
                name: "MaxioSubscriptionClaims",
                columns: table => new
                {
                    Shopper = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    PlanHandle = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    MaxioSubscriptionId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaxioSubscriptionClaims", x => new { x.Shopper, x.PlanHandle });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MaxioFamilyClaims");

            migrationBuilder.DropTable(
                name: "MaxioPlans");

            migrationBuilder.DropTable(
                name: "MaxioShopperCustomers");

            migrationBuilder.DropTable(
                name: "MaxioSubscriptionClaims");

        }
    }
}
