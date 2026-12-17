using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <summary>
/// Sessione dell'agente per canale (Microsoft Agent Framework, serializzata in JSON): chiamate e risultati degli
/// strumenti restano tra una risposta in chat e la successiva. Tabella nuova, nessun dato esistente toccato.
/// </summary>
public partial class _20261217030000_AgentSessions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "AgentSessions",
            columns: table => new
            {
                ChannelId = table.Column<int>(type: "integer", nullable: false),
                Agent = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                State = table.Column<string>(type: "text", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AgentSessions", x => new { x.ChannelId, x.Agent });
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AgentSessions");
    }
}
