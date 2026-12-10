using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ThumbnailState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ThumbnailLastError",
                table: "Videos",
                type: "nvarchar(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ThumbnailState",
                table: "Videos",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ThumbnailUpdatedAtUtc",
                table: "Videos",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Videos_ThumbnailState",
                table: "Videos",
                column: "ThumbnailState");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Videos_ThumbnailState",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "ThumbnailLastError",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "ThumbnailState",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "ThumbnailUpdatedAtUtc",
                table: "Videos");
        }
    }
}
