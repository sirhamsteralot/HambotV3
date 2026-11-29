using Discord;

using HambotV2.Connections;
using HambotV2.Llm;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// The per-guild daily participation reply cap (FR-179): how many chat replies the bot may
    /// post in this server per UTC day; 0 = unlimited, reset restores the configured
    /// <c>Llm:Chat:DefaultDailyReplyCap</c>. Admin tier, guild-only.
    /// </summary>
    internal sealed class LlmReplyCapCommand : ICommand
    {
        private readonly LlmSettings? _settings;

        public LlmReplyCapCommand(LlmSettings? settings = null)
        {
            _settings = settings;
        }

        public string Name => "llmreplycap";
        public string Description => "Shows or sets this server's daily cap on LLM chat replies";
        public string Usage => "llmreplycap [n|reset]";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.Llm;

        /// <summary>Slash surface: the arguments stay free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Omit to show the effective cap, or: a whole number >= 0 (0 = unlimited), or reset");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            // The cap is per-guild state; the DM scope has no guild to manage.
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'llmreplycap' setting is per-server and only available in servers.");
                return;
            }

            int configuredDefault = _settings?.Chat.DefaultDailyReplyCap ?? new LlmChatSettings().DefaultDailyReplyCap;
            var arguments = CommandArguments.Parse(message.Content);
            var setting = context.DbContext.GuildSettings.FirstOrDefault(item => item.GuildId == guildId);

            if (arguments.Count == 0)
            {
                int? storedCap = setting?.LlmReplyDailyCap;
                string effective = storedCap == 0 ? "unlimited (0)" : storedCap?.ToString() ?? configuredDefault.ToString();
                string layer = storedCap is null ? "configured default" : "server override";
                await message.Channel.SendMessageAsync($"LLM daily reply cap for this server: {effective} ({layer}, per UTC day).");
                return;
            }

            string? action = arguments.Get(0);
            if (action == "reset" && arguments.Count == 1)
            {
                (await GuildSettingStore.GetOrAddAsync(context.DbContext, guildId)).LlmReplyDailyCap = null;
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync($"LLM daily reply cap reset — the configured default applies again ({configuredDefault} per UTC day).");
                return;
            }

            if (arguments.Count == 1 && arguments.TryGetInt(0, out int cap) && cap >= 0)
            {
                (await GuildSettingStore.GetOrAddAsync(context.DbContext, guildId)).LlmReplyDailyCap = cap;
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync(cap == 0
                    ? "LLM daily reply cap set to unlimited (0) for this server."
                    : $"LLM daily reply cap set to {cap} per UTC day for this server.");
                return;
            }

            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage} — n is a whole number >= 0 (0 = unlimited), reset restores the configured default ({configuredDefault}).");
        }
    }
}
