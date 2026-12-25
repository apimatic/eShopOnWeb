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
                    Reference = table.Column<string>(type: "nvarchar(72)", maxLength: 72, nullable: false),
                    DispatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Site = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CustomerReference = table.Column<string>(type: "nvarchar(72)", maxLength: 72, nullable: false),
                    FamilyHandle = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    PlanHandle = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    CustomerId = table.Column<int>(type: "int", nullable: true),
                    ProviderId = table.Column<int>(type: "int", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastCheckedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingWriteClaims", x => x.Reference);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BillingWriteClaims_CustomerReference",
                table: "BillingWriteClaims",
                column: "CustomerReference");

            migrationBuilder.CreateIndex(
                name: "IX_BillingWriteClaims_Site_ProviderId_LastCheckedAt",
                table: "BillingWriteClaims",
                columns: new[] { "Site", "ProviderId", "LastCheckedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BillingWriteClaims");
        }
    }
}
