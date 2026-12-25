using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBillingWriteClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BillingWriteClaims",
                columns: table => new
                {
                    Key = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    Site = table.Column<string>(type: "varchar(63)", unicode: false, maxLength: 63, nullable: false),
                    CustomerReference = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false),
                    Reference = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false),
                    PlanHandle = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    ProviderId = table.Column<int>(type: "int", nullable: true),
                    NextCheckAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingWriteClaims", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BillingWriteClaims_Site_CustomerReference",
                table: "BillingWriteClaims",
                columns: new[] { "Site", "CustomerReference" });

            migrationBuilder.CreateIndex(
                name: "IX_BillingWriteClaims_Site_ProviderId_NextCheckAt",
                table: "BillingWriteClaims",
                columns: new[] { "Site", "ProviderId", "NextCheckAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BillingWriteClaims");

        }
    }
}
