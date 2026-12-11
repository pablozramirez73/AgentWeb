using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261209232936_AgentJobQueueAndRunTree : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "ParentRunId",
            table: "AgentRuns",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "RootRunId",
            table: "AgentRuns",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "RunId",
            table: "AgentRuns",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "AgentJobs",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ChannelId = table.Column<int>(type: "integer", nullable: false),
                Agent = table.Column<string>(type: "text", nullable: false),
                TaskId = table.Column<int>(type: "integer", nullable: true),
                Depth = table.Column<int>(type: "integer", nullable: false),
                ThreadId = table.Column<long>(type: "bigint", nullable: true),
                MessageId = table.Column<long>(type: "bigint", nullable: true),
                ParentRunId = table.Column<Guid>(type: "uuid", nullable: true),
                RootRunId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Attempts = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AgentJobs", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AgentRuns_RootRunId",
            table: "AgentRuns",
            column: "RootRunId");

        migrationBuilder.CreateIndex(
            name: "IX_AgentJobs_StartedAt_Id",
            table: "AgentJobs",
            columns: new[] { "StartedAt", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AgentJobs");

        migrationBuilder.DropIndex(
            name: "IX_AgentRuns_RootRunId",
            table: "AgentRuns");

        migrationBuilder.DropColumn(
            name: "ParentRunId",
            table: "AgentRuns");

        migrationBuilder.DropColumn(
            name: "RootRunId",
            table: "AgentRuns");

        migrationBuilder.DropColumn(
            name: "RunId",
            table: "AgentRuns");
    }
}
