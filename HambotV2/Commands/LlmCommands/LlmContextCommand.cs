using Discord;

using HambotV2.Connections;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>Per-guild chat-context opt-in: when on, an LLM update triggered from this server includes its recent messages; off (the default) reads no chat. Admin tier, guild-only.</summary>
    internal sealed class LlmContextCommand : ICommand
    {
        public string Name => "llmcontext";
        public string Description => "Shows or sets this server's LLM chat-context opt-in";
        public string Usage => "llmcontext [on|off]";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.Llm;

        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Omit to show the state, or: on, off");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'llmcontext' setting is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            var setting = context.DbContext.GuildSettings.FirstOrDefault(item => item.GuildId == guildId);

            if (arguments.Count == 0)
            {
                await message.Channel.SendMessageAsync(setting?.LlmIncludeChat == true
                    ? "LLM chat context: ON for this server — !llmupdate run here includes recent messages from this server's readable channels."
                    : "LLM chat context: OFF for this server (default) — no chat is read.");
                return;
            }

            if (!arguments.TryGetString(0, out string action) || (action != "on" && action != "off"))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            (await GuildSettingStore.GetOrAddAsync(context.DbContext, guildId)).LlmIncludeChat = action == "on";
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync(action == "on"
                ? "LLM chat context enabled for this server: !llmupdate run here includes recent messages from this server's readable channels."
                : "LLM chat context disabled for this server — no chat is read for updates run here.");
        }
    }
}
