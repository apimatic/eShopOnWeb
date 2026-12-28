using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

[DbContext(typeof(AppIdentityDbContext))]
[Migration("20261229000100_MaxioSubscriptionBilling")]
public sealed class MaxioSubscriptionBilling : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MaxioCustomerMappings",
            columns: table => new
            {
                UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                CustomerReference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                CustomerId = table.Column<int>(type: "int", nullable: true),
                Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaxioCustomerMappings", x => x.UserId);
                table.ForeignKey(
                    name: "FK_MaxioCustomerMappings_AspNetUsers_UserId",
                    column: x => x.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "MaxioSubscriptionClaims",
            columns: table => new
            {
                ClaimId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                PlanHandle = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                SubscriptionReference = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                CustomerId = table.Column<int>(type: "int", nullable: true),
                SubscriptionId = table.Column<int>(type: "int", nullable: true),
                Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                PlanName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                PriceInCents = table.Column<long>(type: "bigint", nullable: true),
                Interval = table.Column<int>(type: "int", nullable: true),
                IntervalUnit = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                SubscriptionState = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                NextBillingDate = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                NextAssessmentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaxioSubscriptionClaims", x => x.ClaimId);
                table.ForeignKey(
                    name: "FK_MaxioSubscriptionClaims_AspNetUsers_UserId",
                    column: x => x.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_MaxioCustomerMappings_CustomerReference",
            table: "MaxioCustomerMappings",
            column: "CustomerReference",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_MaxioSubscriptionClaims_SubscriptionReference",
            table: "MaxioSubscriptionClaims",
            column: "SubscriptionReference",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "MaxioSubscriptionClaims");
        migrationBuilder.DropTable(name: "MaxioCustomerMappings");
    }
}
