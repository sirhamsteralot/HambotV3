using Discord;
using HambotV2.Connections;
using HambotV2.ReactionHighscores;
using HambotV2.SlashCommands;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// Tracks an emoji for the reaction highscores: <c>reactiontrack &lt;emoji&gt;</c> starts tracking a new emoji;
    /// <c>reactiontrack &lt;emoji&gt; &lt;alias&gt;</c> groups a second emoji under a tracked one, so reactions with
    /// either count on the same board entry. A custom emoji may belong to another server (nitro users can use
    /// those) — only the mention format is validated. Groups are capped at <c>MaxTrackedEmojisPerGuild</c>,
    /// aliases per group at the same cap. Admin tier, guild-only. Every change re-renders the permanent board post.
    /// </summary>
    internal sealed class ReactionTrackCommand : ICommand
    {
        private readonly ReactionHighscoresSettings _settings;
        private readonly ReactionHighscoreService? _service;

        public ReactionTrackCommand(ReactionHighscoresSettings? settings = null, ReactionHighscoreService? service = null)
        {
            _settings = settings ?? new ReactionHighscoresSettings();
            _service = service;
        }

        public string Name => "reactiontrack";
        public string Description => "Tracks an emoji for reaction highscores, or groups a second emoji under a tracked one";
        public string Usage => "reactiontrack <emoji> [<alias emoji grouped under the first>]";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.PermissionsAndSettings;

        /// <summary>Slash surface: the arguments stay free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("<emoji> [<alias emoji grouped under the first>]");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'reactiontrack' setting is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            if (arguments.Count < 1 || arguments.Count > 2 || !ReactionEmojiKey.TryParse(arguments.Get(0), out string emojiKey))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (arguments.Count == 1)
            {
                await TrackNewAsync(message, context, guildId, emojiKey);
                return;
            }

            if (!ReactionEmojiKey.TryParse(arguments.Get(1), out string aliasKey))
            {
                await message.Channel.SendMessageAsync($"'{arguments.Get(1)}' is not a unicode emoji or a custom emoji mention (`<:name:id>`). Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            await GroupAliasAsync(message, context, guildId, emojiKey, aliasKey);
        }

        private async Task TrackNewAsync(IMessage message, ICommandContext context, ulong guildId, string emojiKey)
        {
            if (await context.DbContext.TrackedReactionEmojis.AnyAsync(row => row.GuildId == guildId && row.EmojiKey == emojiKey))
            {
                await message.Channel.SendMessageAsync("That emoji is already tracked.");
                return;
            }
            if (await context.DbContext.TrackedReactionEmojiAliases.AnyAsync(row => row.GuildId == guildId && row.AliasKey == emojiKey))
            {
                await message.Channel.SendMessageAsync("That emoji is already grouped under another tracked emoji.");
                return;
            }

            int count = await context.DbContext.TrackedReactionEmojis.CountAsync(row => row.GuildId == guildId);
            if (count >= _settings.MaxTrackedEmojisPerGuild)
            {
                await message.Channel.SendMessageAsync($"The tracked-emoji cap ({_settings.MaxTrackedEmojisPerGuild}) is reached — untrack one first.");
                return;
            }

            context.DbContext.TrackedReactionEmojis.Add(new DatabaseContext.TrackedReactionEmoji { GuildId = guildId, EmojiKey = emojiKey });
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"Now tracking {emojiKey} for reaction highscores.");
            await RerenderBoardAsync(guildId);
        }

        private async Task GroupAliasAsync(IMessage message, ICommandContext context, ulong guildId, string emojiKey, string aliasKey)
        {
            if (!await context.DbContext.TrackedReactionEmojis.AnyAsync(row => row.GuildId == guildId && row.EmojiKey == emojiKey))
            {
                await message.Channel.SendMessageAsync($"'{emojiKey}' is not tracked — track it first: {context.CommandIdentifier}reactiontrack {emojiKey}");
                return;
            }
            if (aliasKey == emojiKey)
            {
                await message.Channel.SendMessageAsync("An emoji cannot be grouped under itself.");
                return;
            }
            if (await context.DbContext.TrackedReactionEmojis.AnyAsync(row => row.GuildId == guildId && row.EmojiKey == aliasKey))
            {
                await message.Channel.SendMessageAsync("That emoji is already tracked as its own emoji — untrack it first.");
                return;
            }

            var existing = await context.DbContext.TrackedReactionEmojiAliases
                .FirstOrDefaultAsync(row => row.GuildId == guildId && row.AliasKey == aliasKey);
            if (existing is not null)
            {
                await message.Channel.SendMessageAsync($"That emoji is already grouped under {existing.GroupKey}.");
                return;
            }

            int aliasCount = await context.DbContext.TrackedReactionEmojiAliases
                .CountAsync(row => row.GuildId == guildId && row.GroupKey == emojiKey);
            if (aliasCount >= _settings.MaxTrackedEmojisPerGuild)
            {
                await message.Channel.SendMessageAsync($"The alias cap for {emojiKey} ({_settings.MaxTrackedEmojisPerGuild}) is reached — untrack an alias first.");
                return;
            }

            context.DbContext.TrackedReactionEmojiAliases.Add(new DatabaseContext.TrackedReactionEmojiAlias { GuildId = guildId, AliasKey = aliasKey, GroupKey = emojiKey });
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"Now grouping {aliasKey} under {emojiKey} — reactions with either count together.");
            await RerenderBoardAsync(guildId);
        }

        private async Task RerenderBoardAsync(ulong guildId)
        {
            if (_service is not null)
                await _service.RenderBoardAsync(guildId);
        }
    }
}
