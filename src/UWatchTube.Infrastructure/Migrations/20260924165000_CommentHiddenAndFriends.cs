using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CommentHiddenAndFriends : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CommentFriends",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AuthorChannelId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    AuthorName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommentFriends", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CommentHiddenStates",
                columns: table => new
                {
                    VideoCommentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    HiddenAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommentHiddenStates", x => x.VideoCommentId);
                    table.ForeignKey(
                        name: "FK_CommentHiddenStates_VideoComments_VideoCommentId",
                        column: x => x.VideoCommentId,
                        principalTable: "VideoComments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CommentFriends_AuthorChannelId",
                table: "CommentFriends",
                column: "AuthorChannelId",
                unique: true,
                filter: "[AuthorChannelId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CommentFriends_AuthorName",
                table: "CommentFriends",
                column: "AuthorName");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CommentFriends");

            migrationBuilder.DropTable(
                name: "CommentHiddenStates");
        }
    }
}
