using Discord;
using HambotV2.Connections;
using HambotV2.Llm;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// Per-user persona for the dot (FR-236): <c>!dotpersona &lt;text&gt;</c> sets the dot's
    /// personality for the invoker, <c>!dotpersona clear</c> removes the override (the global
    /// persona chain applies again), no args shows the current effective persona.
    /// Tier 0, DM-usable.
    /// </summary>
    internal sealed class DotPersonaCommand : ICommand
    {
        public string Name => "dotpersona";
        public string Description => "Shows or sets your dot's personal persona";
        public string Usage => "dotpersona [clear|<text>]";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;
            var arguments = CommandArguments.Parse(message.Content);
            var setting = await context.DbContext.DotUserSettings.FindAsync([userId]);

            if (arguments.Count == 0)
            {
                string effective = setting?.Persona
                    ?? LlmPersona.ResolveEffective(context.DbContext, guildId: null, new LlmSettings());
                await message.Channel.SendMessageAsync($"Your dot's persona:\n{effective}");
                return;
            }

            string? text = arguments.GetJoined(0);
            if (text == "clear")
            {
                if (setting is not null)
                {
                    setting.Persona = null;
                    await context.DbContext.SaveChangesAsync();
                }
                await message.Channel.SendMessageAsync("Persona override cleared — the global persona applies again.");
                return;
            }

            if (string.IsNullOrWhiteSpace(text) || text.Length > LlmPersona.MaxPersonaLength)
            {
                await message.Channel.SendMessageAsync($"Persona must be 1-{LlmPersona.MaxPersonaLength} characters.");
                return;
            }

            if (setting is null)
            {
                setting = new DatabaseContext.DotUserSetting { DiscordId = userId };
                context.DbContext.DotUserSettings.Add(setting);
            }
            setting.Persona = text;
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync("Your dot's persona has been updated.");
        }
    }
}
