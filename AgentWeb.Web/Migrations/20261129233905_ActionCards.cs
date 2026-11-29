using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261129233905_ActionCards : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ActionCards",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ChannelId = table.Column<int>(type: "integer", nullable: false),
                MessageId = table.Column<long>(type: "bigint", nullable: false),
                TaskId = table.Column<int>(type: "integer", nullable: true),
                Author = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Question = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                Kind = table.Column<int>(type: "integer", nullable: false),
                Options = table.Column<List<string>>(type: "text[]", nullable: false),
                AllowOther = table.Column<bool>(type: "boolean", nullable: false),
                Audience = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AnsweredBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                AnsweredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Selected = table.Column<List<string>>(type: "text[]", nullable: true),
                Other = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ActionCards", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ActionCards_ChannelId",
            table: "ActionCards",
            column: "ChannelId");

        migrationBuilder.CreateIndex(
            name: "IX_ActionCards_MessageId",
            table: "ActionCards",
            column: "MessageId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ActionCards_TaskId",
            table: "ActionCards",
            column: "TaskId",
            filter: "\"TaskId\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ActionCards");
    }
}
