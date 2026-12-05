using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Messaging.Migrations
{
    /// <inheritdoc />
    public partial class CallTrackingTap : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CallTrackingTapOutbox",
                columns: table => new
                {
                    CallTrackingTapOutboxItemId = table.Column<Guid>(type: "TEXT", nullable: false),
                    MessageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AsDialed = table.Column<string>(type: "TEXT", nullable: false),
                    Payload = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    DateCreatedUTC = table.Column<DateTime>(type: "TEXT", nullable: false),
                    NextAttemptUTC = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DateDeliveredUTC = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CallTrackingTapOutbox", x => x.CallTrackingTapOutboxItemId);
                });

            migrationBuilder.CreateTable(
                name: "CallTrackingTaps",
                columns: table => new
                {
                    CallTrackingTapNumberId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AsDialed = table.Column<string>(type: "TEXT", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    DateUpdatedUTC = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CallTrackingTaps", x => x.CallTrackingTapNumberId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CallTrackingTapOutbox_MessageId",
                table: "CallTrackingTapOutbox",
                column: "MessageId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CallTrackingTapOutbox_Status_NextAttemptUTC",
                table: "CallTrackingTapOutbox",
                columns: new[] { "Status", "NextAttemptUTC" });

            migrationBuilder.CreateIndex(
                name: "IX_CallTrackingTaps_AsDialed",
                table: "CallTrackingTaps",
                column: "AsDialed",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CallTrackingTapOutbox");

            migrationBuilder.DropTable(
                name: "CallTrackingTaps");
        }
    }
}
