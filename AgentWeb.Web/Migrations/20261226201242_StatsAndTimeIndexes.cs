using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261226201242_StatsAndTimeIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Tasks_ChannelId",
            table: "Tasks");

        migrationBuilder.CreateIndex(
            name: "IX_Tasks_ChannelId_UpdatedAt",
            table: "Tasks",
            columns: new[] { "ChannelId", "UpdatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Messages_ChannelId_At",
            table: "Messages",
            columns: new[] { "ChannelId", "At" });

        migrationBuilder.CreateIndex(
            name: "IX_AgentRuns_Agent_StartedAt",
            table: "AgentRuns",
            columns: new[] { "Agent", "StartedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Tasks_ChannelId_UpdatedAt",
            table: "Tasks");

        migrationBuilder.DropIndex(
            name: "IX_Messages_ChannelId_At",
            table: "Messages");

        migrationBuilder.DropIndex(
            name: "IX_AgentRuns_Agent_StartedAt",
            table: "AgentRuns");

        migrationBuilder.CreateIndex(
            name: "IX_Tasks_ChannelId",
            table: "Tasks",
            column: "ChannelId");
    }
}
