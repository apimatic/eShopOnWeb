using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBillingClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BillingClaims",
                columns: table => new
                {
                    Reference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Scope = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CustomerReference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    PlanHandle = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    ProviderId = table.Column<int>(type: "int", nullable: true),
                    NextCheckAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingClaims", x => x.Reference);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BillingClaims_Scope_CustomerReference",
                table: "BillingClaims",
                columns: new[] { "Scope", "CustomerReference" });

            migrationBuilder.CreateIndex(
                name: "IX_BillingClaims_Scope_ProviderId_NextCheckAt",
                table: "BillingClaims",
                columns: new[] { "Scope", "ProviderId", "NextCheckAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BillingClaims");
        }
    }
}
