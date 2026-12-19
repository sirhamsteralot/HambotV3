using Discord;
using HambotV2.Connections;
using HambotV2.Llm;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Per-user persona for the assist (FR-236): <c>!assistpersona &lt;text&gt;</c> sets the assist's
    /// personality for the invoker, <c>!assistpersona clear</c> removes the override (the global
    /// persona chain applies again), no args shows the current effective persona.
    /// Tier 0, DM-usable.
    /// </summary>
    internal sealed class AssistPersonaCommand : ICommand
    {
        private readonly LlmSettings? _settings;

        public AssistPersonaCommand(LlmSettings? settings = null)
        {
            _settings = settings;
        }

        public string Name => "assistpersona";
        public string Description => "Shows or sets your assist's personal persona";
        public string Usage => "assistpersona [clear|<text>]";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;
            var arguments = CommandArguments.Parse(message.Content);
            var setting = await context.DbContext.AssistUserSettings.FindAsync([userId]);

            if (arguments.Count == 0)
            {
                // The same injected settings the assist itself resolves from — a fresh
                // LlmSettings would skip the Llm:Persona configuration layer.
                string effective = setting?.Persona
                    ?? LlmPersona.ResolveEffective(context.DbContext, guildId: null, _settings ?? new LlmSettings());
                await message.Channel.SendMessageAsync($"Your assist's persona:\n{effective}");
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
                setting = new DatabaseContext.AssistUserSetting { DiscordId = userId };
                context.DbContext.AssistUserSettings.Add(setting);
            }
            setting.Persona = text;
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync("Your assist's persona has been updated.");
        }
    }
}
