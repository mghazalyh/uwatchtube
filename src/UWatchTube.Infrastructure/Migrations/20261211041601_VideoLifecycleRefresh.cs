using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class VideoLifecycleRefresh : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Availability",
                table: "Videos",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MetadataRefreshAttempts",
                table: "Videos",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MetadataRefreshedAtUtc",
                table: "Videos",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextMetadataRefreshAtUtc",
                table: "Videos",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ScheduledStartAtUtc",
                table: "Videos",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Videos_NextMetadataRefreshAtUtc",
                table: "Videos",
                column: "NextMetadataRefreshAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Videos_NextMetadataRefreshAtUtc",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "Availability",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "MetadataRefreshAttempts",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "MetadataRefreshedAtUtc",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "NextMetadataRefreshAtUtc",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "ScheduledStartAtUtc",
                table: "Videos");
        }
    }
}
