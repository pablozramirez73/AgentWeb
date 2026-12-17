using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <summary>
/// Approvazione dei tool (MCP con "Richiede approvazione"): la card di approvazione conserva la sessione dell'agente
/// (Microsoft Agent Framework, serializzata in JSON) e le richieste in attesa, per riprendere il task dopo la risposta.
/// Colonna nullable senza default: nessuna riscrittura della tabella.
/// </summary>
public partial class _20261217000000_ActionCardApprovalState : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ApprovalState",
            table: "ActionCards",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ApprovalState",
            table: "ActionCards");
    }
}
