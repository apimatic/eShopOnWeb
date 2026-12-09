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
                    IdentityKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    TargetKey = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    MindbodyBookingId = table.Column<long>(type: "bigint", nullable: true),
                    MindbodyClientId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MindbodyClassId = table.Column<int>(type: "int", nullable: true),
                    StartTime = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EndTime = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Description = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    UpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioBookings", x => new { x.IdentityKey, x.Kind, x.TargetKey });
                });

            migrationBuilder.CreateTable(
                name: "StudioClients",
                columns: table => new
                {
                    IdentityKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    MindbodyClientId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    HomeLocationId = table.Column<int>(type: "int", nullable: false),
                    State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioClients", x => x.IdentityKey);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StudioBookings_IdentityKey_Kind_MindbodyBookingId",
                table: "StudioBookings",
                columns: new[] { "IdentityKey", "Kind", "MindbodyBookingId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StudioBookings");

            migrationBuilder.DropTable(
                name: "StudioClients");        }
    }
}
