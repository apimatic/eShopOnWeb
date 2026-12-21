using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSpinwheelUserLink : Migration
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
                    EShopUserName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    SpinwheelUserId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    ActiveRefreshRequestId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SpinwheelUserLinks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SpinwheelUserLinks_EShopUserName",
                table: "SpinwheelUserLinks",
                column: "EShopUserName",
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
