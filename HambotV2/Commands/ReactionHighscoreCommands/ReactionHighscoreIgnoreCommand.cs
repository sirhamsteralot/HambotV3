using Discord;
using HambotV2.Connections;
using HambotV2.ReactionHighscores;
using HambotV2.SlashCommands;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// Manages the guild's excluded-message set: a message id never scores, never announces, and never appears
    /// on any board; its score rows are retained (suppressed, not deleted) and count again on un-exclude.
    /// <c>list</c> shows the set, <c>clear</c> empties it (capped at <c>MaxExcludedMessagesPerGuild</c>).
    /// Admin tier, guild-only. Every change re-renders the permanent board post.
    /// </summary>
    internal sealed class ReactionHighscoreIgnoreCommand : ICommand
    {
        private readonly ReactionHighscoresSettings _settings;
        private readonly ReactionHighscoreService? _service;

        public ReactionHighscoreIgnoreCommand(ReactionHighscoresSettings? settings = null, ReactionHighscoreService? service = null)
        {
            _settings = settings ?? new ReactionHighscoresSettings();
            _service = service;
        }

        public string Name => "reactionhighscoreignore";
        public string Description => "Excludes messages from reaction highscores by id, or lists/clears the exclusions";
        public string Usage => "reactionhighscoreignore <message-id | list | clear>";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.PermissionsAndSettings;

        /// <summary>Slash surface: the operation stays free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("A message id to exclude, or: list, clear");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'reactionhighscoreignore' setting is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            string? first = arguments.Get(0);
            if (string.IsNullOrWhiteSpace(first))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (first == "list")
            {
                List<ulong> excluded = await context.DbContext.ExcludedReactionMessages
                    .Where(row => row.GuildId == guildId)
                    .OrderBy(row => row.MessageId)
                    .Select(row => row.MessageId)
                    .ToListAsync();
                await message.Channel.SendMessageAsync(excluded.Count == 0
                    ? "No messages are excluded from reaction highscores on this server."
                    : $"Excluded messages ({excluded.Count}/{_settings.MaxExcludedMessagesPerGuild}): {string.Join(' ', excluded)}");
                return;
            }

            if (first == "clear")
            {
                List<DatabaseContext.ExcludedReactionMessage> rows = await context.DbContext.ExcludedReactionMessages
                    .Where(row => row.GuildId == guildId).ToListAsync();
                context.DbContext.ExcludedReactionMessages.RemoveRange(rows);
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync($"Cleared all {rows.Count} excluded message(s) — their scores count again.");
                await RerenderBoardAsync(guildId);
                return;
            }

            if (!ulong.TryParse(first, out ulong messageId))
            {
                await message.Channel.SendMessageAsync($"'{first}' is not a message id. Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (await context.DbContext.ExcludedReactionMessages.AnyAsync(row => row.GuildId == guildId && row.MessageId == messageId))
            {
                await message.Channel.SendMessageAsync("That message is already excluded.");
                return;
            }

            int count = await context.DbContext.ExcludedReactionMessages.CountAsync(row => row.GuildId == guildId);
            if (count >= _settings.MaxExcludedMessagesPerGuild)
            {
                await message.Channel.SendMessageAsync($"The exclusion cap ({_settings.MaxExcludedMessagesPerGuild}) is reached — clear some first.");
                return;
            }

            context.DbContext.ExcludedReactionMessages.Add(new DatabaseContext.ExcludedReactionMessage { GuildId = guildId, MessageId = messageId });
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"Message {messageId} is now excluded from reaction highscores — it never scores, announces, or appears on a board.");
            await RerenderBoardAsync(guildId);
        }

        private async Task RerenderBoardAsync(ulong guildId)
        {
            if (_service is not null)
                await _service.RenderBoardAsync(guildId);
        }
    }
}
