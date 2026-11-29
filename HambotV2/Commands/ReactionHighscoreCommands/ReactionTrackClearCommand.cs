using Discord;
using HambotV2.Connections;
using HambotV2.ReactionHighscores;
using HambotV2.SlashCommands;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// Clears the guild's whole tracked-emoji set, including all grouped aliases. Admin tier, guild-only.
    /// Re-renders the permanent board post.
    /// </summary>
    internal sealed class ReactionTrackClearCommand : ICommand
    {
        private readonly ReactionHighscoreService? _service;

        public ReactionTrackClearCommand(ReactionHighscoreService? service = null)
        {
            _service = service;
        }

        public string Name => "reactiontrackclear";
        public string Description => "Clears all emojis tracked for reaction highscores, including grouped aliases";
        public string Usage => "reactiontrackclear";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.PermissionsAndSettings;

        public ApplicationCommandDeclaration? ApplicationCommand => ApplicationCommandDeclaration.NoArguments;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'reactiontrackclear' setting is per-server and only available in servers.");
                return;
            }

            List<DatabaseContext.TrackedReactionEmoji> groups = await context.DbContext.TrackedReactionEmojis
                .Where(row => row.GuildId == guildId).ToListAsync();
            List<DatabaseContext.TrackedReactionEmojiAlias> aliases = await context.DbContext.TrackedReactionEmojiAliases
                .Where(row => row.GuildId == guildId).ToListAsync();
            context.DbContext.TrackedReactionEmojiAliases.RemoveRange(aliases);
            context.DbContext.TrackedReactionEmojis.RemoveRange(groups);
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"Cleared all {groups.Count} tracked emoji(s) and {aliases.Count} grouped alias(es) for this server.");

            if (_service is not null)
                await _service.RenderBoardAsync(guildId);
        }
    }
}
