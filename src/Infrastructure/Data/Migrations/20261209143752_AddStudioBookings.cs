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
                name: "StudioAppointmentBookings",
                columns: table => new
                {
                    IdentityKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    SessionTypeId = table.Column<int>(type: "int", nullable: false),
                    StartUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    EndUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    BookingId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MindbodyClientId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MindbodyAppointmentId = table.Column<long>(type: "bigint", nullable: true),
                    StaffId = table.Column<long>(type: "bigint", nullable: false),
                    LocationId = table.Column<int>(type: "int", nullable: false),
                    State = table.Column<int>(type: "int", nullable: false),
                    ClaimedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioAppointmentBookings", x => new { x.IdentityKey, x.SessionTypeId, x.StartUtc });
                });

            migrationBuilder.CreateTable(
                name: "StudioClassBookings",
                columns: table => new
                {
                    IdentityKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    MindbodyClassId = table.Column<int>(type: "int", nullable: false),
                    BookingId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MindbodyClientId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    State = table.Column<int>(type: "int", nullable: false),
                    StartUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    EndUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ClaimedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioClassBookings", x => new { x.IdentityKey, x.MindbodyClassId });
                });

            migrationBuilder.CreateTable(
                name: "StudioClients",
                columns: table => new
                {
                    IdentityKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    State = table.Column<int>(type: "int", nullable: false),
                    MindbodyClientId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    HomeLocationId = table.Column<int>(type: "int", nullable: false),
                    ClaimedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioClients", x => x.IdentityKey);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StudioAppointmentBookings_BookingId",
                table: "StudioAppointmentBookings",
                column: "BookingId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StudioClassBookings_BookingId",
                table: "StudioClassBookings",
                column: "BookingId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StudioAppointmentBookings");

            migrationBuilder.DropTable(
                name: "StudioClassBookings");

            migrationBuilder.DropTable(
                name: "StudioClients");





        }
    }
}
