using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStudioBookings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

            migrationBuilder.CreateTable(
                name: "StudioBookings",
                columns: table => new
                {
                    OwnerUserKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Target = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Generation = table.Column<int>(type: "int", nullable: false),
                    State = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    MindbodyClientId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MindbodyBookingId = table.Column<long>(type: "bigint", nullable: true),
                    ClassId = table.Column<int>(type: "int", nullable: true),
                    SessionTypeId = table.Column<int>(type: "int", nullable: true),
                    StaffId = table.Column<long>(type: "bigint", nullable: true),
                    LocationId = table.Column<int>(type: "int", nullable: true),
                    StartTime = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EndTime = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LeaseUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioBookings", x => new { x.OwnerUserKey, x.Kind, x.Target, x.Generation });
                });

            migrationBuilder.CreateTable(
                name: "StudioCancellations",
                columns: table => new
                {
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    MindbodyBookingId = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    LeaseUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioCancellations", x => new { x.Kind, x.MindbodyBookingId });
                });

            migrationBuilder.CreateTable(
                name: "StudioClients",
                columns: table => new
                {
                    UserKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    MindbodyClientId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    HomeLocationId = table.Column<int>(type: "int", nullable: false),
                    LeaseUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioClients", x => x.UserKey);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StudioBookings_OwnerUserKey_Kind_MindbodyBookingId",
                table: "StudioBookings",
                columns: new[] { "OwnerUserKey", "Kind", "MindbodyBookingId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StudioBookings");

            migrationBuilder.DropTable(
                name: "StudioCancellations");

            migrationBuilder.DropTable(
                name: "StudioClients");

        }
    }
}
