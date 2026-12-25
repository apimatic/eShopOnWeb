using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations;

public partial class AddSubscriptionOperations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SubscriptionOperations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Site = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                IdentityUserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: false),
                ProductHandle = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                Status = table.Column<int>(type: "int", nullable: false),
                RemoteSubscriptionId = table.Column<string>(type: "nvarchar(max)", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_SubscriptionOperations", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "IX_SubscriptionOperations_Site_IdentityUserId_ProductHandle",
            table: "SubscriptionOperations",
            columns: new[] { "Site", "IdentityUserId", "ProductHandle" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "SubscriptionOperations");
    }
}
