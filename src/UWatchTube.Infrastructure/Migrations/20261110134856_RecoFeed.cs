using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RecoFeed : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ImportedFrom",
                table: "Videos",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsRecoPlaceholder",
                table: "Channels",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "RecoAdmissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    YouTubeVideoId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    LocalVideoId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    JobId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    AcceptedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Error = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoAdmissions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RecoAdmissions_AcceptedAtUtc",
                table: "RecoAdmissions",
                column: "AcceptedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_RecoAdmissions_YouTubeVideoId",
                table: "RecoAdmissions",
                column: "YouTubeVideoId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RecoAdmissions");

            migrationBuilder.DropColumn(
                name: "ImportedFrom",
                table: "Videos");

            migrationBuilder.DropColumn(
                name: "IsRecoPlaceholder",
                table: "Channels");
        }
    }
}
