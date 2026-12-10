using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UWatchTube.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DownloadPriorityFifo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // All downloads share one priority so claiming is strict FIFO by
            // creation time: high-priority live re-enqueues can no longer
            // starve scanner auto-downloads forever.
            migrationBuilder.Sql(
                "UPDATE [Jobs] SET [Priority] = 10 WHERE [Type] = 3 AND [Priority] <> 10 AND [Status] IN (0, 1, 5)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
