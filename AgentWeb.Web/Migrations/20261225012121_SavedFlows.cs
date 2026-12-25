using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261225012121_SavedFlows : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "FlowPlan",
            table: "Tasks",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "FlowResults",
            table: "Tasks",
            type: "jsonb",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "SavedFlows",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                Coordinator = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Phases = table.Column<string>(type: "jsonb", nullable: false),
                CreatedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SavedFlows", x => x.Id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SavedFlows");

        migrationBuilder.DropColumn(
            name: "FlowPlan",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "FlowResults",
            table: "Tasks");
    }
}
