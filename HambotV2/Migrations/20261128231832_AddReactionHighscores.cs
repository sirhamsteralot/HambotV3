using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HambotV2.Migrations
{
    /// <inheritdoc />
    public partial class AddReactionHighscores : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ReactionHighscoreBoardChannelId",
                table: "GuildSettings",
                type: "numeric(20,0)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReactionHighscoreBoardMessageId",
                table: "GuildSettings",
                type: "numeric(20,0)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReactionHighscoreChannelId",
                table: "GuildSettings",
                type: "numeric(20,0)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ExcludedReactionMessages",
                columns: table => new
                {
                    GuildId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    MessageId = table.Column<decimal>(type: "numeric(20,0)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExcludedReactionMessages", x => new { x.GuildId, x.MessageId });
                });

            migrationBuilder.CreateTable(
                name: "ReactionHighscores",
                columns: table => new
                {
                    GuildId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    EmojiKey = table.Column<string>(type: "text", nullable: false),
                    MessageId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    ChannelId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    AuthorId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    PeakScore = table.Column<int>(type: "integer", nullable: false),
                    AnnouncementPostId = table.Column<decimal>(type: "numeric(20,0)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReactionHighscores", x => new { x.GuildId, x.EmojiKey, x.MessageId });
                });

            migrationBuilder.CreateTable(
                name: "ReactionScores",
                columns: table => new
                {
                    GuildId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    MessageId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    EmojiKey = table.Column<string>(type: "text", nullable: false),
                    ReactorId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    ChannelId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    AuthorId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    TimestampUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReactionScores", x => new { x.GuildId, x.MessageId, x.EmojiKey, x.ReactorId });
                });

            migrationBuilder.CreateTable(
                name: "TrackedReactionEmojis",
                columns: table => new
                {
                    GuildId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    EmojiKey = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrackedReactionEmojis", x => new { x.GuildId, x.EmojiKey });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ExcludedReactionMessages");

            migrationBuilder.DropTable(
                name: "ReactionHighscores");

            migrationBuilder.DropTable(
                name: "ReactionScores");

            migrationBuilder.DropTable(
                name: "TrackedReactionEmojis");

            migrationBuilder.DropColumn(
                name: "ReactionHighscoreBoardChannelId",
                table: "GuildSettings");

            migrationBuilder.DropColumn(
                name: "ReactionHighscoreBoardMessageId",
                table: "GuildSettings");

            migrationBuilder.DropColumn(
                name: "ReactionHighscoreChannelId",
                table: "GuildSettings");
        }
    }
}
