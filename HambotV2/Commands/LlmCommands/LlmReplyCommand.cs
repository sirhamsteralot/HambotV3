using Discord;

using HambotV2.Connections;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// The per-guild chat-participation opt-in (FR-170): when on, the bot occasionally joins the
    /// conversation in this server's allowlisted channels; off (the default) means it never
    /// triggers, reads chat for, or posts participation replies. Works without an
    /// <c>Llm:ApiKey</c> (like <c>!llmcontext</c>) — runs then simply report inactive. Admin tier, guild-only.
    /// </summary>
    internal sealed class LlmReplyCommand : ICommand
    {
        public string Name => "llmreply";
        public string Description => "Shows or sets this server's LLM chat-participation opt-in";
        public string Usage => "llmreply [on|off]";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.Llm;

        /// <summary>Slash surface: the operation stays free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Omit to show the state, or: on, off");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            // The opt-in is per-guild state; the DM scope has no guild to manage.
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'llmreply' setting is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            var setting = context.DbContext.GuildSettings.FirstOrDefault(item => item.GuildId == guildId);

            if (arguments.Count == 0)
            {
                await message.Channel.SendMessageAsync(setting?.LlmReplyEnabled == true
                    ? "LLM chat participation: ON for this server — the bot occasionally replies in this server's LLM channels."
                    : "LLM chat participation: OFF for this server (default) — the bot never triggers, reads chat for, or posts participation replies here.");
                return;
            }

            if (!arguments.TryGetString(0, out string action) || (action != "on" && action != "off"))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            (await GuildSettingStore.GetOrAddAsync(context.DbContext, guildId)).LlmReplyEnabled = action == "on";
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync(action == "on"
                ? "LLM chat participation enabled for this server: the bot occasionally replies in this server's LLM channels (see !llmchannels, !llmreplycap, !llmkeywords)."
                : "LLM chat participation disabled for this server — it never triggers, reads chat for, or posts participation replies here.");
        }
    }
}
