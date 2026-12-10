using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CommentReplies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ParentYouTubeCommentId",
                table: "VideoComments",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_VideoComments_VideoId_ParentYouTubeCommentId",
                table: "VideoComments",
                columns: new[] { "VideoId", "ParentYouTubeCommentId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_VideoComments_VideoId_ParentYouTubeCommentId",
                table: "VideoComments");

            migrationBuilder.DropColumn(
                name: "ParentYouTubeCommentId",
                table: "VideoComments");
        }
    }
}
