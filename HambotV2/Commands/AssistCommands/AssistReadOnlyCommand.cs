using Discord;
using HambotV2.Connections;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Read-only mode (FR-247): when on, the assist converses but takes no actions (no command
    /// execution, no connector calls). Tier 0, DM-usable.
    /// </summary>
    internal sealed class AssistReadOnlyCommand : ICommand
    {
        public string Name => "assistreadonly";
        public string Description => "Shows or sets your assist's read-only mode (converse but no actions)";
        public string Usage => "assistreadonly [on|off]";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;
            var arguments = CommandArguments.Parse(message.Content);
            var setting = await context.DbContext.AssistUserSettings.FindAsync([userId]);

            if (arguments.Count == 0)
            {
                await message.Channel.SendMessageAsync(setting?.ReadOnly == true
                    ? "Read-only mode is ON — your assist converses but takes no actions."
                    : "Read-only mode is OFF — your assist can take actions on your behalf.");
                return;
            }

            if (!arguments.TryGetString(0, out string action) || (action != "on" && action != "off"))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (setting is null)
            {
                setting = new DatabaseContext.AssistUserSetting { DiscordId = userId };
                context.DbContext.AssistUserSettings.Add(setting);
            }
            setting.ReadOnly = action == "on";
            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync(action == "on"
                ? "Read-only mode ON — your assist converses but takes no actions."
                : "Read-only mode OFF — your assist can take actions again.");
        }
    }
}
