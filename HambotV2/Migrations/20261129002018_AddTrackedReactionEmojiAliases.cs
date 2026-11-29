using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HambotV2.Migrations
{
    /// <inheritdoc />
    public partial class AddTrackedReactionEmojiAliases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TrackedReactionEmojiAliases",
                columns: table => new
                {
                    GuildId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    AliasKey = table.Column<string>(type: "text", nullable: false),
                    GroupKey = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrackedReactionEmojiAliases", x => new { x.GuildId, x.AliasKey });
                });

            migrationBuilder.CreateIndex(
                name: "IX_TrackedReactionEmojiAliases_GuildId_GroupKey",
                table: "TrackedReactionEmojiAliases",
                columns: new[] { "GuildId", "GroupKey" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TrackedReactionEmojiAliases");
        }
    }
}
