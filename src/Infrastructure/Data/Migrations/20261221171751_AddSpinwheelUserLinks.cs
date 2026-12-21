using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSpinwheelUserLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SpinwheelUserLinks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    BuyerId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    SpinwheelUserId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    LinkedOnUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SpinwheelUserLinks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SpinwheelUserLinks_BuyerId",
                table: "SpinwheelUserLinks",
                column: "BuyerId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SpinwheelUserLinks_SpinwheelUserId",
                table: "SpinwheelUserLinks",
                column: "SpinwheelUserId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SpinwheelUserLinks");
        }
    }
}
