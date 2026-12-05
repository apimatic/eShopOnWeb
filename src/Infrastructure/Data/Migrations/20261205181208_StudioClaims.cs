using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class StudioClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {





            migrationBuilder.CreateTable(
                name: "StudioBookingClaims",
                columns: table => new
                {
                    BookingKey = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    OwnerShopperId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    MindbodyBookingId = table.Column<long>(type: "bigint", nullable: true),
                    ClassId = table.Column<int>(type: "int", nullable: true),
                    StaffId = table.Column<int>(type: "int", nullable: true),
                    LocationId = table.Column<int>(type: "int", nullable: true),
                    SessionTypeId = table.Column<int>(type: "int", nullable: true),
                    StartTime = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EndTime = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ClaimedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioBookingClaims", x => x.BookingKey);
                });

            migrationBuilder.CreateTable(
                name: "StudioCancelClaims",
                columns: table => new
                {
                    Kind = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    BookingId = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    OwnerShopperId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    ClaimedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioCancelClaims", x => new { x.Kind, x.BookingId });
                });

            migrationBuilder.CreateTable(
                name: "StudioClientClaims",
                columns: table => new
                {
                    ShopperId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    MindbodyClientId = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    NewId = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    HomeLocationId = table.Column<int>(type: "int", nullable: false),
                    ClaimedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioClientClaims", x => x.ShopperId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StudioBookingClaims_OwnerShopperId_Kind_MindbodyBookingId",
                table: "StudioBookingClaims",
                columns: new[] { "OwnerShopperId", "Kind", "MindbodyBookingId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StudioBookingClaims");

            migrationBuilder.DropTable(
                name: "StudioCancelClaims");

            migrationBuilder.DropTable(
                name: "StudioClientClaims");





        }
    }
}
