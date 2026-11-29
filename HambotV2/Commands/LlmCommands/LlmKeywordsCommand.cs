using Discord;

using HambotV2.Connections;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// The per-guild participation keyword trigger list (FR-174): keywords are matched
    /// case-insensitively as whole words; changes apply from the next message, no restart.
    /// Admin tier, guild-only.
    /// </summary>
    internal sealed class LlmKeywordsCommand : ICommand
    {
        public string Name => "llmkeywords";
        public string Description => "Manages this server's LLM participation keywords";
        public string Usage => "llmkeywords [add <keyword...>|remove <keyword...>|clear]";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.Llm;

        /// <summary>Slash surface: the arguments stay free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("As on the text surface, e.g. 'add hamster', 'remove hamster', or clear; no arguments lists them");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            // The keyword list is per-guild state; the DM scope has no guild to manage.
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'llmkeywords' setting is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            var rows = context.DbContext.GuildLlmKeywords.Where(row => row.GuildId == guildId).ToList();

            if (arguments.Count == 0)
            {
                string listed = string.Join(", ", rows.Select(row => $"`{row.Keyword}`").OrderBy(keyword => keyword, StringComparer.Ordinal));
                await message.Channel.SendMessageAsync(rows.Count > 0
                    ? $"LLM participation keywords for this server ({rows.Count}): {listed} — matched case-insensitively as whole words"
                    : "LLM participation keywords: none configured — only @mentions, name mentions, and replies to the bot trigger.");
                return;
            }

            string? action = arguments.Get(0);
            if (action == "clear" && arguments.Count == 1)
            {
                context.DbContext.GuildLlmKeywords.RemoveRange(rows);
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync("LLM participation keywords cleared.");
                return;
            }

            if ((action == "add" || action == "remove") && arguments.Count >= 2)
            {
                string? keyword = arguments.GetJoined(1)?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(keyword))
                {
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
                }
                if (keyword.Length > DatabaseContext.GuildLlmKeyword.MaxKeywordLength)
                {
                    await message.Channel.SendMessageAsync($"That keyword is too long — at most {DatabaseContext.GuildLlmKeyword.MaxKeywordLength} characters.");
                    return;
                }

                var existing = rows.FirstOrDefault(row => row.Keyword == keyword);
                if (action == "add")
                {
                    if (existing is not null)
                    {
                        await message.Channel.SendMessageAsync($"`{keyword}` is already a participation keyword of this server.");
                        return;
                    }

                    context.DbContext.GuildLlmKeywords.Add(new DatabaseContext.GuildLlmKeyword { GuildId = guildId, Keyword = keyword });
                    await context.DbContext.SaveChangesAsync();
                    await message.Channel.SendMessageAsync($"Added `{keyword}` as a participation keyword — applies from the next message.");
                    return;
                }

                if (existing is null)
                {
                    await message.Channel.SendMessageAsync($"`{keyword}` is not a participation keyword of this server.");
                    return;
                }

                context.DbContext.GuildLlmKeywords.Remove(existing);
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync($"Removed `{keyword}` from the participation keywords.");
                return;
            }

            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
        }
    }
}
