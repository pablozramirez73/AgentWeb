using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261210082646_TaskPlansAndFlows : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<List<int>>(
            name: "DependsOn",
            table: "Tasks",
            type: "integer[]",
            nullable: false,
            defaultValueSql: "'{}'"); // task già esistenti: nessuna dipendenza

        migrationBuilder.AddColumn<bool>(
            name: "NeedsApproval",
            table: "Tasks",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<int>(
            name: "ParentTaskId",
            table: "Tasks",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "Flows",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Name = table.Column<string>(type: "text", nullable: false),
                NameKey = table.Column<string>(type: "text", nullable: false),
                Description = table.Column<string>(type: "text", nullable: false),
                Steps = table.Column<string>(type: "jsonb", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Flows", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Tasks_ParentTaskId",
            table: "Tasks",
            column: "ParentTaskId");

        migrationBuilder.CreateIndex(
            name: "IX_Flows_NameKey",
            table: "Flows",
            column: "NameKey",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Flows");

        migrationBuilder.DropIndex(
            name: "IX_Tasks_ParentTaskId",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "DependsOn",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "NeedsApproval",
            table: "Tasks");

        migrationBuilder.DropColumn(
            name: "ParentTaskId",
            table: "Tasks");
    }
}
