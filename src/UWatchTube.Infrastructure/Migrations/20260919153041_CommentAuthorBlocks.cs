using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CommentAuthorBlocks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AuthorChannelId",
                table: "VideoComments",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BlockedCommentAuthors",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AuthorChannelId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    AuthorName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    YouTubeReportStatus = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    BlockedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    FirstSeenVideoId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BlockedCommentAuthors", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VideoComments_AuthorChannelId",
                table: "VideoComments",
                column: "AuthorChannelId");

            migrationBuilder.CreateIndex(
                name: "IX_BlockedCommentAuthors_AuthorChannelId",
                table: "BlockedCommentAuthors",
                column: "AuthorChannelId",
                unique: true,
                filter: "[AuthorChannelId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_BlockedCommentAuthors_AuthorName",
                table: "BlockedCommentAuthors",
                column: "AuthorName");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BlockedCommentAuthors");

            migrationBuilder.DropIndex(
                name: "IX_VideoComments_AuthorChannelId",
                table: "VideoComments");

            migrationBuilder.DropColumn(
                name: "AuthorChannelId",
                table: "VideoComments");
        }
    }
}
