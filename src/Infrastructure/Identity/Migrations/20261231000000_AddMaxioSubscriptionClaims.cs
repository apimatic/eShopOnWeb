using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261231000000_AddMaxioSubscriptionClaims")]
public sealed class AddMaxioSubscriptionClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MaxioCustomerClaims",
            columns: table => new
            {
                UserId = table.Column<string>(type: "nvarchar(450)", nullable: false),
                CustomerReference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                CustomerId = table.Column<int>(type: "int", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaxioCustomerClaims", claim => claim.UserId);
                table.ForeignKey(
                    name: "FK_MaxioCustomerClaims_AspNetUsers_UserId",
                    column: claim => claim.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "MaxioSubscriptionClaims",
            columns: table => new
            {
                UserId = table.Column<string>(type: "nvarchar(450)", nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                SubscriptionReference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                SubscriptionId = table.Column<int>(type: "int", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaxioSubscriptionClaims", claim => claim.SubscriptionReference);
                table.ForeignKey(
                    name: "FK_MaxioSubscriptionClaims_AspNetUsers_UserId",
                    column: claim => claim.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_MaxioCustomerClaims_CustomerReference",
            table: "MaxioCustomerClaims",
            column: "CustomerReference",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_MaxioSubscriptionClaims_UserId",
            table: "MaxioSubscriptionClaims",
            column: "UserId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "MaxioSubscriptionClaims");
        migrationBuilder.DropTable(name: "MaxioCustomerClaims");
    }
}
