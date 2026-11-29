using Discord;
using HambotV2.Connections;
using HambotV2.ReactionHighscores;
using HambotV2.SlashCommands;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// Stops tracking an emoji: a tracked (group) emoji is removed together with its grouped aliases;
    /// a grouped alias is removed on its own. Admin tier, guild-only. Every change re-renders the permanent board post.
    /// </summary>
    internal sealed class ReactionUntrackCommand : ICommand
    {
        private readonly ReactionHighscoreService? _service;

        public ReactionUntrackCommand(ReactionHighscoreService? service = null)
        {
            _service = service;
        }

        public string Name => "reactionuntrack";
        public string Description => "Stops tracking an emoji (with its grouped aliases), or removes a single grouped alias";
        public string Usage => "reactionuntrack <emoji>";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.PermissionsAndSettings;

        /// <summary>Slash surface: the argument stays free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("<emoji>");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'reactionuntrack' setting is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            if (arguments.Count != 1 || !ReactionEmojiKey.TryParse(arguments.Get(0), out string emojiKey))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            var group = await context.DbContext.TrackedReactionEmojis
                .FirstOrDefaultAsync(row => row.GuildId == guildId && row.EmojiKey == emojiKey);
            if (group is not null)
            {
                List<DatabaseContext.TrackedReactionEmojiAlias> aliases = await context.DbContext.TrackedReactionEmojiAliases
                    .Where(row => row.GuildId == guildId && row.GroupKey == emojiKey)
                    .ToListAsync();
                context.DbContext.TrackedReactionEmojiAliases.RemoveRange(aliases);
                context.DbContext.TrackedReactionEmojis.Remove(group);
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync(aliases.Count > 0
                    ? $"No longer tracking {emojiKey} (and its {aliases.Count} grouped alias(es))."
                    : $"No longer tracking {emojiKey}.");
                await RerenderBoardAsync(guildId);
                return;
            }

            var alias = await context.DbContext.TrackedReactionEmojiAliases
                .FirstOrDefaultAsync(row => row.GuildId == guildId && row.AliasKey == emojiKey);
            if (alias is not null)
            {
                context.DbContext.TrackedReactionEmojiAliases.Remove(alias);
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync($"No longer grouping {emojiKey} under {alias.GroupKey}.");
                await RerenderBoardAsync(guildId);
                return;
            }

            await message.Channel.SendMessageAsync("That emoji is not tracked.");
        }

        private async Task RerenderBoardAsync(ulong guildId)
        {
            if (_service is not null)
                await _service.RenderBoardAsync(guildId);
        }
    }
}
