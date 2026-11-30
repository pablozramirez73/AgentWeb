using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261130080744_DaemonSecrets : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "KeyX",
            table: "DaemonMachines",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "KeyY",
            table: "DaemonMachines",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Agent",
            table: "DaemonDeliveries",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "DeliveredAt",
            table: "ActionCards",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "KeyX",
            table: "ActionCards",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "KeyY",
            table: "ActionCards",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Machine",
            table: "ActionCards",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RecipientOwner",
            table: "ActionCards",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Sealed",
            table: "ActionCards",
            type: "character varying(8192)",
            maxLength: 8192,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SecretName",
            table: "ActionCards",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_ActionCards_RecipientOwner_KeyX",
            table: "ActionCards",
            columns: new[] { "RecipientOwner", "KeyX" },
            filter: "\"Sealed\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ActionCards_RecipientOwner_KeyX",
            table: "ActionCards");

        migrationBuilder.DropColumn(
            name: "KeyX",
            table: "DaemonMachines");

        migrationBuilder.DropColumn(
            name: "KeyY",
            table: "DaemonMachines");

        migrationBuilder.DropColumn(
            name: "Agent",
            table: "DaemonDeliveries");

        migrationBuilder.DropColumn(
            name: "DeliveredAt",
            table: "ActionCards");

        migrationBuilder.DropColumn(
            name: "KeyX",
            table: "ActionCards");

        migrationBuilder.DropColumn(
            name: "KeyY",
            table: "ActionCards");

        migrationBuilder.DropColumn(
            name: "Machine",
            table: "ActionCards");

        migrationBuilder.DropColumn(
            name: "RecipientOwner",
            table: "ActionCards");

        migrationBuilder.DropColumn(
            name: "Sealed",
            table: "ActionCards");

        migrationBuilder.DropColumn(
            name: "SecretName",
            table: "ActionCards");
    }
}
