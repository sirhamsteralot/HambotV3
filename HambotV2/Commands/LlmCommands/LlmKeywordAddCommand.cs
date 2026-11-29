using Discord;

using HambotV2.Connections;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// Adds a whole list of LLM participation keywords at once: a comma-separated list, each entry
    /// trimmed, lowercased, and at most 100 characters; multi-word keywords are allowed, a keyword
    /// cannot contain a comma. Already-configured entries are reported, not re-added. Changes apply
    /// from the next message, no restart. Admin tier, guild-only.
    /// </summary>
    internal sealed class LlmKeywordAddCommand : ICommand
    {
        public string Name => "llmkeywordadd";
        public string Description => "Adds LLM participation keywords to this server, a whole list at once";
        public string Usage => "llmkeywordadd <keyword[, keyword...]>";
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
                await message.Channel.SendMessageAsync("The 'llmkeywordadd' command is per-server and only available in servers.");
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
            var added = new List<string>();
            var already = new List<string>();
            var tooLong = new List<string>();

            foreach (string keyword in keywords)
            {
                if (keyword.Length > DatabaseContext.GuildLlmKeyword.MaxKeywordLength)
                {
                    tooLong.Add(keyword);
                    continue;
                }
                if (rows.Any(row => row.Keyword == keyword))
                {
                    already.Add(keyword);
                    continue;
                }

                var row = new DatabaseContext.GuildLlmKeyword { GuildId = guildId, Keyword = keyword };
                context.DbContext.GuildLlmKeywords.Add(row);
                rows.Add(row);
                added.Add(keyword);
            }

            if (added.Count > 0)
                await context.DbContext.SaveChangesAsync();

            var parts = new List<string>();
            if (added.Count > 0)
                parts.Add($"Added {Format(added)} as participation keywords — applies from the next message.");
            if (already.Count > 0)
                parts.Add($"Already keywords: {Format(already)}.");
            if (tooLong.Count > 0)
                parts.Add($"Too long, at most {DatabaseContext.GuildLlmKeyword.MaxKeywordLength} characters: {Format(tooLong)}.");
            await message.Channel.SendMessageAsync(string.Join(' ', parts));
        }

        private static string Format(List<string> keywords) =>
            string.Join(", ", keywords.Select(keyword => $"`{keyword}`"));
    }
}
