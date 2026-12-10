using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261210090812_A2ASessionsAndExchanges : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "A2AExchanges",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Agent = table.Column<string>(type: "text", nullable: false),
                Caller = table.Column<string>(type: "text", nullable: false),
                ContextId = table.Column<string>(type: "text", nullable: false),
                Question = table.Column<string>(type: "text", nullable: false),
                Answer = table.Column<string>(type: "text", nullable: false),
                At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_A2AExchanges", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "A2ASessions",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Agent = table.Column<string>(type: "text", nullable: false),
                Key = table.Column<string>(type: "text", nullable: false),
                ContextId = table.Column<string>(type: "text", nullable: false),
                TaskId = table.Column<string>(type: "text", nullable: true),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_A2ASessions", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_A2AExchanges_Agent_Caller_ContextId_Id",
            table: "A2AExchanges",
            columns: new[] { "Agent", "Caller", "ContextId", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_A2ASessions_Agent_Key",
            table: "A2ASessions",
            columns: new[] { "Agent", "Key" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "A2AExchanges");

        migrationBuilder.DropTable(
            name: "A2ASessions");
    }
}
