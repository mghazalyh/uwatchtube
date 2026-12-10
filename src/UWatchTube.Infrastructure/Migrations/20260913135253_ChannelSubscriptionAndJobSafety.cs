using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ChannelSubscriptionAndJobSafety : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Jobs_DedupeKey",
                table: "Jobs");

            migrationBuilder.AddColumn<bool>(
                name: "IsSubscribed",
                table: "Channels",
                type: "bit",
                nullable: false,
                defaultValue: true);

            // Legacy processing states predate the truthful pipeline vocabulary.
            migrationBuilder.Sql("UPDATE [Videos] SET [ProcessingState]='Discovered' WHERE [ProcessingState]='Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_DedupeKey",
                table: "Jobs",
                column: "DedupeKey",
                unique: true,
                filter: "[DedupeKey] IS NOT NULL AND [Status] IN (0, 1, 5)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Jobs_DedupeKey",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "IsSubscribed",
                table: "Channels");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_DedupeKey",
                table: "Jobs",
                column: "DedupeKey");
        }
    }
}
