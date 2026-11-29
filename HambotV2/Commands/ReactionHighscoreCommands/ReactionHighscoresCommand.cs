using Discord;
using HambotV2.ReactionHighscores;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// The on-demand reaction-highscore board: posts the top entries per tracked emoji (or one emoji),
    /// ranked by peak — rank, jump link, author as plain text, peak count — into the invoking channel.
    /// Tier 0, guild-only, text-only (community-facing).
    /// </summary>
    internal sealed class ReactionHighscoresCommand : ICommand
    {
        private readonly ReactionHighscoreService? _service;
        private readonly ReactionHighscoresSettings _settings;

        public ReactionHighscoresCommand(ReactionHighscoreService? service = null, ReactionHighscoresSettings? settings = null)
        {
            _service = service;
            _settings = settings ?? new ReactionHighscoresSettings();
        }

        public string Name => "reactionhighscores";
        public string Description => "Shows this server's emoji reaction highscores (ranked by peak)";
        public string Usage => "reactionhighscores [emoji] [top N]";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.General;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'reactionhighscores' board is per-server and only available in servers.");
                return;
            }

            if (_service is null)
            {
                await message.Channel.SendMessageAsync("Reaction highscores are not configured on this installation.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            if (arguments.Count > 2)
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            string? emojiKey = null;
            int? topCount = null;
            if (arguments.Count >= 1)
            {
                if (arguments.TryGetInt(0, out int first) && first > 0)
                {
                    topCount = first;
                }
                else if (ReactionEmojiKey.TryParse(arguments.Get(0), out string parsed))
                {
                    emojiKey = parsed;
                    if (arguments.Count == 2 && arguments.TryGetInt(1, out int second) && second > 0)
                        topCount = second;
                }
                else
                {
                    await message.Channel.SendMessageAsync($"'{arguments.Get(0)}' is not a unicode emoji or a custom emoji mention (`<:name:id>`).");
                    return;
                }
            }

            if (emojiKey is not null && !context.DbContext.TrackedReactionEmojis.Any(row => row.GuildId == guildId && row.EmojiKey == emojiKey)
                && !context.DbContext.TrackedReactionEmojiAliases.Any(row => row.GuildId == guildId && row.AliasKey == emojiKey))
            {
                await message.Channel.SendMessageAsync($"That emoji is not tracked on this server — see `{context.CommandIdentifier}reactiontracklist`.");
                return;
            }

            int resolvedTopCount = Math.Clamp(topCount ?? _settings.TopCount, 1, _settings.TopCount);

            if (!context.DbContext.TrackedReactionEmojis.Any(row => row.GuildId == guildId))
            {
                await message.Channel.SendMessageAsync($"No emojis are tracked on this server yet — an admin can add one with `{context.CommandIdentifier}reactiontrack <emoji>`.");
                return;
            }

            string board = await _service.RenderOnDemandBoardAsync(guildId, emojiKey, resolvedTopCount);
            await message.Channel.SendMessageAsync(board, allowedMentions: AllowedMentions.None);
        }
    }
}
