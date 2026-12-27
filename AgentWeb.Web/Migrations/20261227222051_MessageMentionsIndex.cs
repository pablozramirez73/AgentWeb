using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261227222051_MessageMentionsIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MessageMentions",
            columns: table => new
            {
                MessageId = table.Column<long>(type: "bigint", nullable: false),
                Handle = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                ChannelId = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MessageMentions", x => new { x.MessageId, x.Handle });
                table.ForeignKey(
                    name: "FK_MessageMentions_Messages_MessageId",
                    column: x => x.MessageId,
                    principalTable: "Messages",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.Sql("""
            INSERT INTO "MessageMentions" ("MessageId", "ChannelId", "Handle")
            SELECT DISTINCT m."Id", m."ChannelId", lower(match[1])
            FROM "Messages" m
            CROSS JOIN LATERAL regexp_matches(m."Text", '(?:^|[^[:alnum:]_.-])@([[:alnum:]_-]+(?:\.[[:alnum:]_-]+)*)', 'g') AS match
            WHERE m."Kind" <> 2
              AND m."Text" LIKE '%@%'
              AND length(match[1]) <= 256
            ON CONFLICT ("MessageId", "Handle") DO NOTHING;
            """);

        migrationBuilder.CreateIndex(
            name: "IX_Messages_Author_ChannelId_Id",
            table: "Messages",
            columns: new[] { "Author", "ChannelId", "Id" })
            .Annotation("Npgsql:IndexInclude", new[] { "ParentId" });

        migrationBuilder.CreateIndex(
            name: "IX_MessageMentions_Handle_ChannelId_MessageId",
            table: "MessageMentions",
            columns: new[] { "Handle", "ChannelId", "MessageId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "MessageMentions");

        migrationBuilder.DropIndex(
            name: "IX_Messages_Author_ChannelId_Id",
            table: "Messages");
    }
}
