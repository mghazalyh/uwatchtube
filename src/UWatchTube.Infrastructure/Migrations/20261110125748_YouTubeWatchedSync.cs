using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class YouTubeWatchedSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "YouTubeSyncAttempts",
                table: "PlaybackProgress",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "YouTubeSyncError",
                table: "PlaybackProgress",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "YouTubeSyncedAtUtc",
                table: "PlaybackProgress",
                type: "datetimeoffset",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "YouTubeSyncAttempts",
                table: "PlaybackProgress");

            migrationBuilder.DropColumn(
                name: "YouTubeSyncError",
                table: "PlaybackProgress");

            migrationBuilder.DropColumn(
                name: "YouTubeSyncedAtUtc",
                table: "PlaybackProgress");
        }
    }
}
