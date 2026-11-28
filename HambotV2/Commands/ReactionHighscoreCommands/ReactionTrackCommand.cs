using Discord;
using HambotV2.Connections;
using HambotV2.ReactionHighscores;
using HambotV2.SlashCommands;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// Manages the guild's tracked-emoji set for the reaction highscores: <c>add</c> (a unicode emoji or a
    /// custom emoji of this guild, capped), <c>remove</c>, <c>list</c>, <c>clear</c>. Admin tier, guild-only.
    /// Every change re-renders the permanent board post.
    /// </summary>
    internal sealed class ReactionTrackCommand : ICommand
    {
        private readonly ReactionHighscoresSettings _settings;
        private readonly ReactionHighscoreService? _service;
        private readonly IReactionHighscoreGateway? _gateway;

        public ReactionTrackCommand(ReactionHighscoresSettings? settings = null, ReactionHighscoreService? service = null, IReactionHighscoreGateway? gateway = null)
        {
            _settings = settings ?? new ReactionHighscoresSettings();
            _service = service;
            _gateway = gateway;
        }

        public string Name => "reactiontrack";
        public string Description => "Adds, removes, or lists the emojis this server's reaction highscores track";
        public string Usage => "reactiontrack <add <emoji> | remove <emoji> | list | clear>";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.PermissionsAndSettings;

        /// <summary>Slash surface: the operation stays free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("add <emoji> | remove <emoji> | list | clear");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'reactiontrack' setting is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            if (arguments.Count < 1 || !arguments.TryGetString(0, out string action))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            switch (action)
            {
                case "list":
                    await ListAsync(message, context, guildId);
                    return;
                case "clear":
                    await ClearAsync(message, guildId, context);
                    return;
                case "add":
                case "remove":
                    await AddOrRemoveAsync(message, context, guildId, action);
                    return;
                default:
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
            }
        }

        private async Task ListAsync(IMessage message, ICommandContext context, ulong guildId)
        {
            List<string> tracked = await context.DbContext.TrackedReactionEmojis
                .Where(row => row.GuildId == guildId)
                .OrderBy(row => row.EmojiKey)
                .Select(row => row.EmojiKey)
                .ToListAsync();
            await message.Channel.SendMessageAsync(tracked.Count == 0
                ? "No emojis are tracked on this server yet."
                : $"Tracked emojis ({tracked.Count}/{_settings.MaxTrackedEmojisPerGuild}): {string.Join(' ', tracked)}");
        }

        private async Task ClearAsync(IMessage message, ulong guildId, ICommandContext context)
        {
            List<DatabaseContext.TrackedReactionEmoji> rows = await context.DbContext.TrackedReactionEmojis
                .Where(row => row.GuildId == guildId).ToListAsync();
            context.DbContext.TrackedReactionEmojis.RemoveRange(rows);
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"Cleared all {rows.Count} tracked emoji(s) for this server.");
            await RerenderBoardAsync(guildId);
        }

        private async Task AddOrRemoveAsync(IMessage message, ICommandContext context, ulong guildId, string action)
        {
            var arguments = CommandArguments.Parse(message.Content);
            if (arguments.Count != 2 || !ReactionEmojiKey.TryParse(arguments.Get(1), out string emojiKey))
            {
                await message.Channel.SendMessageAsync(action == "add"
                    ? $"Usage: {context.CommandIdentifier}reactiontrack add <unicode emoji | custom emoji mention>"
                    : $"Usage: {context.CommandIdentifier}reactiontrack remove <unicode emoji | custom emoji mention>");
                return;
            }

            // A custom emoji must resolve inside this guild.
            if (emojiKey.StartsWith('<') && _gateway is not null)
            {
                ulong emojiId = ulong.Parse(emojiKey.Split(':')[2].TrimEnd('>'));
                if (!_gateway.IsGuildEmoji(guildId, emojiId))
                {
                    await message.Channel.SendMessageAsync("That custom emoji does not exist in this server.");
                    return;
                }
            }

            var existing = await context.DbContext.TrackedReactionEmojis
                .FirstOrDefaultAsync(row => row.GuildId == guildId && row.EmojiKey == emojiKey);

            if (action == "add")
            {
                if (existing is not null)
                {
                    await message.Channel.SendMessageAsync("That emoji is already tracked.");
                    return;
                }

                int count = await context.DbContext.TrackedReactionEmojis.CountAsync(row => row.GuildId == guildId);
                if (count >= _settings.MaxTrackedEmojisPerGuild)
                {
                    await message.Channel.SendMessageAsync($"The tracked-emoji cap ({_settings.MaxTrackedEmojisPerGuild}) is reached — remove one first.");
                    return;
                }

                context.DbContext.TrackedReactionEmojis.Add(new DatabaseContext.TrackedReactionEmoji { GuildId = guildId, EmojiKey = emojiKey });
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync($"Now tracking {emojiKey} for reaction highscores.");
            }
            else
            {
                if (existing is null)
                {
                    await message.Channel.SendMessageAsync("That emoji is not tracked.");
                    return;
                }

                context.DbContext.TrackedReactionEmojis.Remove(existing);
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync($"No longer tracking {emojiKey}.");
            }

            await RerenderBoardAsync(guildId);
        }

        private async Task RerenderBoardAsync(ulong guildId)
        {
            if (_service is not null)
                await _service.RenderBoardAsync(guildId);
        }
    }
}
