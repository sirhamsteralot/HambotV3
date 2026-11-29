using Discord;
using HambotV2.Connections;
using HambotV2.ReactionHighscores;
using HambotV2.SlashCommands;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// Lists the emojis tracked for the reaction highscores and, per tracked emoji, its grouped aliases.
    /// Admin tier, guild-only.
    /// </summary>
    internal sealed class ReactionTrackListCommand : ICommand
    {
        private readonly ReactionHighscoresSettings _settings;

        public ReactionTrackListCommand(ReactionHighscoresSettings? settings = null)
        {
            _settings = settings ?? new ReactionHighscoresSettings();
        }

        public string Name => "reactiontracklist";
        public string Description => "Lists the emojis tracked for reaction highscores and their grouped aliases";
        public string Usage => "reactiontracklist";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.PermissionsAndSettings;

        public ApplicationCommandDeclaration? ApplicationCommand => ApplicationCommandDeclaration.NoArguments;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'reactiontracklist' setting is per-server and only available in servers.");
                return;
            }

            List<string> tracked = await context.DbContext.TrackedReactionEmojis
                .Where(row => row.GuildId == guildId)
                .OrderBy(row => row.EmojiKey)
                .Select(row => row.EmojiKey)
                .ToListAsync();

            if (tracked.Count == 0)
            {
                await message.Channel.SendMessageAsync($"No emojis are tracked on this server yet — add one with `{context.CommandIdentifier}reactiontrack <emoji>`.");
                return;
            }

            List<DatabaseContext.TrackedReactionEmojiAlias> aliases = await context.DbContext.TrackedReactionEmojiAliases
                .Where(row => row.GuildId == guildId)
                .ToListAsync();

            var lines = tracked.Select(emoji =>
            {
                List<string> grouped = aliases.Where(row => row.GroupKey == emoji).Select(row => row.AliasKey).ToList();
                return grouped.Count > 0 ? $"{emoji} (grouped: {string.Join(' ', grouped)})" : emoji;
            });

            await message.Channel.SendMessageAsync($"Tracked emojis ({tracked.Count}/{_settings.MaxTrackedEmojisPerGuild}):\n{string.Join('\n', lines)}");
        }
    }
}
