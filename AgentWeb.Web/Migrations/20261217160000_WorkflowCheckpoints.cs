using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <summary>
/// Checkpoint dei workflow di Microsoft Agent Framework (WorkflowCheckpointStore): un workflow riprende dall'ultimo
/// dopo un riavvio del server. Tabella nuova, nessun dato esistente toccato.
/// </summary>
public partial class _20261217160000_WorkflowCheckpoints : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "WorkflowCheckpoints",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                SessionId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                CheckpointId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ParentId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Value = table.Column<string>(type: "text", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WorkflowCheckpoints", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_WorkflowCheckpoints_SessionId_CheckpointId",
            table: "WorkflowCheckpoints",
            columns: new[] { "SessionId", "CheckpointId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_WorkflowCheckpoints_SessionId_Id",
            table: "WorkflowCheckpoints",
            columns: new[] { "SessionId", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "WorkflowCheckpoints");
    }
}
