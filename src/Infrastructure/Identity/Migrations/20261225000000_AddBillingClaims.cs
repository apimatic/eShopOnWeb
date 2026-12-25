using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations;

public partial class AddBillingClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BillingClaims",
            columns: table => new
            {
                Id = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                AttemptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                Reference = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                CollectionMethod = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                CustomerId = table.Column<int>(type: "int", nullable: true),
                ProviderId = table.Column<int>(type: "int", nullable: true),
                State = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LastReconciledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_BillingClaims", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "IX_BillingClaims_State_LastReconciledAt_CreatedAt",
            table: "BillingClaims",
            columns: new[] { "State", "LastReconciledAt", "CreatedAt" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "BillingClaims");
}
