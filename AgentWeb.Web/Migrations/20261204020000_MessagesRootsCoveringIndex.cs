using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <summary>
/// Feed della pagina Attività (P78-01): indice parziale sui soli messaggi fuori dai thread, con Author e Kind inclusi,
/// così l'ultimo messaggio e il conteggio dei non letti di ogni canale si leggono dall'indice (index-only scan) senza toccare l'heap.
/// CREATE INDEX non concorrente: blocca le scritture su "Messages" per la durata della costruzione (secondi anche con centinaia di migliaia di righe).
/// </summary>
public partial class _20261204020000_MessagesRootsCoveringIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_Messages_ChannelId_Id_Roots",
            table: "Messages",
            columns: new[] { "ChannelId", "Id" },
            filter: "\"ParentId\" IS NULL")
            .Annotation("Npgsql:IndexInclude", new[] { "Author", "Kind" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Messages_ChannelId_Id_Roots",
            table: "Messages");
    }
}
