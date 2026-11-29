using Discord;

using HambotV2.Connections;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// Removes a whole list of LLM participation keywords at once: a comma-separated list, each entry
    /// trimmed and lowercased; multi-word keywords are allowed, a keyword cannot contain a comma.
    /// Entries that are not configured are reported, not an error. Changes apply from the next
    /// message, no restart. Admin tier, guild-only.
    /// </summary>
    internal sealed class LlmKeywordRemoveCommand : ICommand
    {
        public string Name => "llmkeywordremove";
        public string Description => "Removes LLM participation keywords from this server, a whole list at once";
        public string Usage => "llmkeywordremove <keyword[, keyword...]>";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.Llm;

        /// <summary>Slash surface: the arguments stay free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Comma-separated keywords, e.g. 'hamster, big wheel, rat'; multi-word keywords are allowed");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            // The keyword list is per-guild state; the DM scope has no guild to manage.
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'llmkeywordremove' command is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            List<string>? keywords = LlmCommandSupport.ParseKeywordList(arguments.GetRaw());
            if (keywords is null)
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            var rows = context.DbContext.GuildLlmKeywords.Where(row => row.GuildId == guildId).ToList();
            var removed = new List<string>();
            var missing = new List<string>();

            foreach (string keyword in keywords)
            {
                var row = rows.FirstOrDefault(item => item.Keyword == keyword);
                if (row is null)
                {
                    missing.Add(keyword);
                    continue;
                }

                context.DbContext.GuildLlmKeywords.Remove(row);
                rows.Remove(row);
                removed.Add(keyword);
            }

            if (removed.Count > 0)
                await context.DbContext.SaveChangesAsync();

            var parts = new List<string>();
            if (removed.Count > 0)
                parts.Add($"Removed {Format(removed)} from the participation keywords.");
            if (missing.Count > 0)
                parts.Add($"Not participation keywords of this server: {Format(missing)}.");
            await message.Channel.SendMessageAsync(string.Join(' ', parts));
        }

        private static string Format(List<string> keywords) =>
            string.Join(", ", keywords.Select(keyword => $"`{keyword}`"));
    }
}
