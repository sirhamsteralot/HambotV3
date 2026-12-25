using Discord;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.SystemCommands
{
    /// <summary>
    /// The operator agent's tier ceiling in this guild; the agent itself can never change the ceiling that governs it.
    /// </summary>
    internal sealed class AgentTierCommand : ICommand
    {
        public string Name => "agenttier";
        public string Description => "Shows, sets, or clears the tier the operator agent (the MCP integration) acts at in this server";
        public string Usage => "agenttier [<tier 0-4> | clear]";
        public int DefaultPermissionTier => PermissionTier.Owner;
        public CommandCategory Category => CommandCategory.PermissionsAndSettings;

        /// <summary>Slash surface: free-form argument so <c>&lt;tier&gt;</c> and <c>clear</c> parse exactly as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Omit to show, or: a tier 0-4, or clear");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("This command manages per-server settings and is only available in servers");
                return;
            }

            // The ceiling governs the agent itself, so the agent must never change it (run_command acts as the agent).
            if (message is VirtualCommandMessage { OperatorAgentUserId: not null })
            {
                await message.Channel.SendMessageAsync("The operator agent cannot change its own tier in this server");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);

            if (arguments.Count == 0)
            {
                await SendCurrentTierAsync(message, context, guildId);
                return;
            }

            string action = arguments.Get(0)!;
            int? newTier;
            if (action == "clear")
            {
                newTier = null;
            }
            else if (!int.TryParse(action, out int parsed) || !PermissionTier.IsValid(parsed))
            {
                await message.Channel.SendMessageAsync(
                    $"The tier must be a whole number {PermissionTier.Minimum} to {PermissionTier.Maximum}. Usage: {context.CommandIdentifier}{Usage}");
                return;
            }
            else
            {
                newTier = parsed;
            }

            context.GuildSettings.SetOperatorAgentTier(guildId, newTier, context.DbContext);
            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync(newTier is null
                ? $"The operator agent tier was reset to the default (everyone, tier {PermissionTier.Everyone}) in this server"
                : $"The operator agent now acts at tier {newTier} ({PermissionTier.GetName(newTier.Value)}) in this server");
        }

        private static async Task SendCurrentTierAsync(IMessage message, ICommandContext context, ulong guildId)
        {
            var setting = await context.DbContext.GuildSettings.FindAsync(guildId);
            int? storedTier = setting?.OperatorAgentTier;

            await message.Channel.SendMessageAsync(storedTier is int tier
                ? $"The operator agent acts at tier {tier} ({PermissionTier.GetName(tier)}) in this server"
                : $"The operator agent acts at the default, tier {PermissionTier.Everyone} (everyone), in this server; raise it with a tier 1-{PermissionTier.Maximum}");
        }
    }
}
