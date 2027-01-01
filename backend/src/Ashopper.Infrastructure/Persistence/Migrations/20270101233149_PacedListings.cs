using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ashopper.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PacedListings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PriceDays",
                table: "Offers",
                type: "integer",
                nullable: false,
                defaultValue: 2);

            // x-kom is read slowly from now on; prices it already gave must last until their page comes up again.
            migrationBuilder.Sql("""UPDATE "Offers" SET "PriceDays" = 21 WHERE "SourceKey" = 'x-kom-listing'""");

            migrationBuilder.CreateTable(
                name: "ListingProgress",
                columns: table => new
                {
                    SourceKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CategorySlug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    NextPage = table.Column<int>(type: "integer", nullable: false),
                    WindowStart = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    PagesInWindow = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ListingProgress", x => x.SourceKey);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ListingProgress");

            migrationBuilder.DropColumn(
                name: "PriceDays",
                table: "Offers");
        }
    }
}
