using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSpinwheelLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SpinwheelLinks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    BuyerId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    SpinwheelUserId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    LinkedOn = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PendingRefreshRequestId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    PendingRefreshStartedOn = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Version = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SpinwheelLinks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SpinwheelLinks_BuyerId",
                table: "SpinwheelLinks",
                column: "BuyerId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SpinwheelLinks_SpinwheelUserId",
                table: "SpinwheelLinks",
                column: "SpinwheelUserId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SpinwheelLinks");
        }
    }
}
