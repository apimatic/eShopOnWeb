using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Microsoft.eShopWeb.Infrastructure.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddEnrollmentReviewDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                table: "SubscriptionEnrollments",
                type: "datetimeoffset",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<bool>(
                name: "NeedsReview",
                table: "SubscriptionEnrollments",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PlanHandle",
                table: "SubscriptionEnrollments",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ProductFamilyHandle",
                table: "SubscriptionEnrollments",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "SiteKey",
                table: "SubscriptionEnrollments",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "UserId",
                table: "SubscriptionEnrollments",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "SubscriptionEnrollments");

            migrationBuilder.DropColumn(
                name: "NeedsReview",
                table: "SubscriptionEnrollments");

            migrationBuilder.DropColumn(
                name: "PlanHandle",
                table: "SubscriptionEnrollments");

            migrationBuilder.DropColumn(
                name: "ProductFamilyHandle",
                table: "SubscriptionEnrollments");

            migrationBuilder.DropColumn(
                name: "SiteKey",
                table: "SubscriptionEnrollments");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "SubscriptionEnrollments");
        }
    }
}
