using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261227210446_AgentVotes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "RequestId",
            table: "ActionCards",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "AgentReplies",
            columns: table => new
            {
                MessageId = table.Column<long>(type: "bigint", nullable: false),
                ChannelId = table.Column<int>(type: "integer", nullable: false),
                Agent = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Request = table.Column<string>(type: "text", nullable: false),
                Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AgentReplies", x => x.MessageId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AgentReplies_ChannelId",
            table: "AgentReplies",
            column: "ChannelId");

        // Embedding della richiesta (pgvector), come in Memories: non mappato da EF, lo gestisce AgentVotes. Niente indice HNSW:
        // la ricerca filtra per canale e agente e considera solo le risposte votate, sono poche righe.
        migrationBuilder.Sql("""ALTER TABLE "AgentReplies" ADD COLUMN "Embedding" vector(768);""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AgentReplies");

        migrationBuilder.DropColumn(
            name: "RequestId",
            table: "ActionCards");
    }
}
