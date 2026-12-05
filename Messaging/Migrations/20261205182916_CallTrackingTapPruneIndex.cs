using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Messaging.Migrations
{
    /// <inheritdoc />
    public partial class CallTrackingTapPruneIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_CallTrackingTapOutbox_Status_DateCreatedUTC",
                table: "CallTrackingTapOutbox",
                columns: new[] { "Status", "DateCreatedUTC" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CallTrackingTapOutbox_Status_DateCreatedUTC",
                table: "CallTrackingTapOutbox");
        }
    }
}
