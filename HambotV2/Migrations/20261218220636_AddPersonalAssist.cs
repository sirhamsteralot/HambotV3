using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace HambotV2.Migrations
{
    /// <inheritdoc />
    public partial class AddPersonalAssist : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AssistAllowedUsers",
                columns: table => new
                {
                    DiscordId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    GrantedByDiscordId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    GrantedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistAllowedUsers", x => x.DiscordId);
                });

            migrationBuilder.CreateTable(
                name: "AssistConnectors",
                columns: table => new
                {
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    TokenSecretKey = table.Column<string>(type: "text", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistConnectors", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "AssistMemories",
                columns: table => new
                {
                    DiscordId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Value = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistMemories", x => new { x.DiscordId, x.Key });
                });

            migrationBuilder.CreateTable(
                name: "AssistMessages",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DiscordId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    TimestampUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Role = table.Column<string>(type: "text", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    DiscordMessageId = table.Column<decimal>(type: "numeric(20,0)", nullable: true),
                    FeedbackSignal = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistMessages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AssistUserSettings",
                columns: table => new
                {
                    DiscordId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Persona = table.Column<string>(type: "text", nullable: true),
                    ReadOnly = table.Column<bool>(type: "boolean", nullable: false),
                    DailyDigestEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    DailyDigestHourUtc = table.Column<int>(type: "integer", nullable: true),
                    MemoryExclusions = table.Column<string>(type: "text", nullable: true),
                    CrossGuildAware = table.Column<bool>(type: "boolean", nullable: false),
                    ConnectorsEnabled = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistUserSettings", x => x.DiscordId);
                });

            migrationBuilder.CreateTable(
                name: "AssistWatchTasks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DiscordId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    WatchUrl = table.Column<string>(type: "text", nullable: true),
                    LastContentHash = table.Column<string>(type: "text", nullable: true),
                    CheckIntervalMinutes = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastCheckedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistWatchTasks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AssistMessages_DiscordId_TimestampUtc",
                table: "AssistMessages",
                columns: new[] { "DiscordId", "TimestampUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_AssistWatchTasks_DiscordId",
                table: "AssistWatchTasks",
                column: "DiscordId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AssistAllowedUsers");

            migrationBuilder.DropTable(
                name: "AssistConnectors");

            migrationBuilder.DropTable(
                name: "AssistMemories");

            migrationBuilder.DropTable(
                name: "AssistMessages");

            migrationBuilder.DropTable(
                name: "AssistUserSettings");

            migrationBuilder.DropTable(
                name: "AssistWatchTasks");
        }
    }
}
