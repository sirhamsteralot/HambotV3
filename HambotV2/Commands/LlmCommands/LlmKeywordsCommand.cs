using Discord;

using HambotV2.Connections;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// Lists this server's LLM participation keyword trigger list (whole-word, case-insensitive
    /// matches); <c>clear</c> empties it. Adding and removing live in their own commands,
    /// <c>llmkeywordadd</c> / <c>llmkeywordremove</c>, which take a whole list at once. Changes
    /// apply from the next message, no restart. Admin tier, guild-only.
    /// </summary>
    internal sealed class LlmKeywordsCommand : ICommand
    {
        public string Name => "llmkeywords";
        public string Description => "Lists this server's LLM participation keywords, or clears them";
        public string Usage => "llmkeywords [clear]";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.Llm;

        /// <summary>Slash surface: no arguments lists the keywords, clear empties the list.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Omit to list the keywords, or: clear");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            // The keyword list is per-guild state; the DM scope has no guild to manage.
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'llmkeywords' list is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            var rows = context.DbContext.GuildLlmKeywords.Where(row => row.GuildId == guildId).ToList();

            if (arguments.Count == 0)
            {
                string listed = string.Join(", ", rows.Select(row => $"`{row.Keyword}`").OrderBy(keyword => keyword, StringComparer.Ordinal));
                await message.Channel.SendMessageAsync(rows.Count > 0
                    ? $"LLM participation keywords for this server ({rows.Count}): {listed} — matched case-insensitively as whole words"
                    : "LLM participation keywords: none configured — only @mentions, name mentions, and replies to the bot trigger. Add some with llmkeywordadd.");
                return;
            }

            if (arguments.Get(0) == "clear" && arguments.Count == 1)
            {
                context.DbContext.GuildLlmKeywords.RemoveRange(rows);
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync("LLM participation keywords cleared.");
                return;
            }

            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage} — add keywords with {context.CommandIdentifier}llmkeywordadd <keyword[, keyword...]>, remove with {context.CommandIdentifier}llmkeywordremove <keyword[, keyword...]>");
        }
    }
}
