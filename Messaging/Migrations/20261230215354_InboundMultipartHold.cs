using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Messaging.Migrations;

/// <inheritdoc />
public partial class _20261230215354_InboundMultipartHold : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "InboundPartGroups",
            columns: table => new
            {
                InboundPartGroupId = table.Column<Guid>(type: "TEXT", nullable: false),
                From = table.Column<string>(type: "TEXT", nullable: false),
                To = table.Column<string>(type: "TEXT", nullable: false),
                Total = table.Column<int>(type: "INTEGER", nullable: false),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                ReleaseReason = table.Column<string>(type: "TEXT", nullable: false),
                FirstPartUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastPartUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ReleasedUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                ForwardId = table.Column<Guid>(type: "TEXT", nullable: false),
                MessageRecordId = table.Column<Guid>(type: "TEXT", nullable: false),
                MergedContent = table.Column<string>(type: "TEXT", nullable: false),
                Queued = table.Column<bool>(type: "INTEGER", nullable: false),
                Forwarded = table.Column<bool>(type: "INTEGER", nullable: false),
                ForwardAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                NextAttemptUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastError = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InboundPartGroups", x => x.InboundPartGroupId);
            });

        migrationBuilder.CreateTable(
            name: "InboundPartHolds",
            columns: table => new
            {
                InboundPartHoldId = table.Column<Guid>(type: "TEXT", nullable: false),
                InboundPartGroupId = table.Column<Guid>(type: "TEXT", nullable: false),
                From = table.Column<string>(type: "TEXT", nullable: false),
                To = table.Column<string>(type: "TEXT", nullable: false),
                Part = table.Column<int>(type: "INTEGER", nullable: false),
                Total = table.Column<int>(type: "INTEGER", nullable: false),
                Content = table.Column<string>(type: "TEXT", nullable: false),
                MessageRecordId = table.Column<Guid>(type: "TEXT", nullable: false),
                ForwardedMessageId = table.Column<Guid>(type: "TEXT", nullable: false),
                ToForward = table.Column<string>(type: "TEXT", nullable: false),
                ReceivedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InboundPartHolds", x => x.InboundPartHoldId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_InboundPartGroups_Status_From_To_Total",
            table: "InboundPartGroups",
            columns: new[] { "Status", "From", "To", "Total" });

        migrationBuilder.CreateIndex(
            name: "IX_InboundPartGroups_Status_NextAttemptUtc",
            table: "InboundPartGroups",
            columns: new[] { "Status", "NextAttemptUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_InboundPartHolds_From_To_ReceivedUtc",
            table: "InboundPartHolds",
            columns: new[] { "From", "To", "ReceivedUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_InboundPartHolds_InboundPartGroupId",
            table: "InboundPartHolds",
            column: "InboundPartGroupId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "InboundPartGroups");

        migrationBuilder.DropTable(
            name: "InboundPartHolds");
    }
}
