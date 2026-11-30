using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentWeb.Web.Migrations;

/// <inheritdoc />
public partial class _20261130074607_ReactionsAndAttachments : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Attachments",
            columns: table => new
            {
                Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ChannelId = table.Column<int>(type: "integer", nullable: false),
                UploadedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                FileName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                ContentType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Size = table.Column<int>(type: "integer", nullable: false),
                Data = table.Column<byte[]>(type: "bytea", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Attachments", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Reactions",
            columns: table => new
            {
                MessageId = table.Column<long>(type: "bigint", nullable: false),
                UserName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Emoji = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                ChannelId = table.Column<int>(type: "integer", nullable: false),
                At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Reactions", x => new { x.MessageId, x.UserName, x.Emoji });
            });

        migrationBuilder.CreateIndex(
            name: "IX_Attachments_ChannelId",
            table: "Attachments",
            column: "ChannelId");

        migrationBuilder.CreateIndex(
            name: "IX_Reactions_ChannelId_MessageId",
            table: "Reactions",
            columns: new[] { "ChannelId", "MessageId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Attachments");

        migrationBuilder.DropTable(
            name: "Reactions");
    }
}
