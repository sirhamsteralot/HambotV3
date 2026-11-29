using Discord;

using HambotV2.Connections;
using HambotV2.Llm;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// The single command for this server's LLM chat-participation knobs: no arguments lists every
    /// knob with its effective value and layer (server override vs configured <c>Llm:Chat:*</c>
    /// default); <c>&lt;knob&gt;</c> shows one knob; <c>&lt;knob&gt; &lt;value&gt;</c> stores a
    /// per-guild override in the <c>GuildLlmChatSetting</c> table (validated against the knob's
    /// range); <c>&lt;knob&gt; reset</c> drops the override. Overrides apply from the next message,
    /// no restart; the daily reply cap stays with <c>llmreplycap</c> and the check interval stays
    /// global config. Server-owner tier, guild-only.
    /// </summary>
    internal sealed class LlmParticipationCommand : ICommand
    {
        private readonly LlmSettings? _settings;

        public LlmParticipationCommand(LlmSettings? settings = null)
        {
            _settings = settings;
        }

        public string Name => "llmparticipation";
        public string Description => "Shows or overrides this server's LLM chat-participation knobs";
        public string Usage => "llmparticipation [knob [value|reset]]";
        public int DefaultPermissionTier => PermissionTier.Owner;
        public CommandCategory Category => CommandCategory.Llm;

        /// <summary>Slash surface: the arguments stay free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Omit to list all knobs; or <knob>, <knob> <value>, <knob> reset");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            // The knobs are per-guild state; the DM scope has no guild to manage.
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'llmparticipation' settings are per-server and only available in servers.");
                return;
            }

            LlmChatSettings configured = _settings?.Chat ?? new LlmChatSettings();
            var arguments = CommandArguments.Parse(message.Content);
            var rows = context.DbContext.GuildLlmChatSettings.Where(row => row.GuildId == guildId).ToList();

            string Effective(LlmChatKnob knob, out bool overridden)
            {
                var row = rows.FirstOrDefault(item => item.Key == knob.Name);
                if (row is not null && knob.Parse(row.Value) is { } value)
                {
                    overridden = true;
                    return knob.Format(value);
                }
                overridden = false;
                return knob.Format(knob.Get(configured));
            }

            if (arguments.Count == 0)
            {
                var lines = LlmChatSettings.Knobs.Select(knob =>
                {
                    string effective = Effective(knob, out bool overridden);
                    return $"`{knob.Name}` = {effective} ({(overridden ? "server override" : "configured default")}) — {knob.Description}";
                });
                lines = lines.Append($"The daily reply cap is managed separately: {context.CommandIdentifier}llmreplycap. The check interval stays global config (Llm:Chat:CheckIntervalMinutes).");
                await message.Channel.SendMessageAsync("LLM chat participation knobs for this server:\n" + string.Join('\n', lines));
                return;
            }

            var knob = LlmChatSettings.FindKnob(arguments.Get(0));
            if (knob is null)
            {
                string knobList = string.Join(", ", LlmChatSettings.Knobs.Select(item => $"`{item.Name}`"));
                await message.Channel.SendMessageAsync($"Unknown knob. Knobs: {knobList}.\nUsage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (arguments.Count == 1)
            {
                string effective = Effective(knob, out bool overridden);
                await message.Channel.SendMessageAsync($"`{knob.Name}` = {effective} ({(overridden ? "server override" : "configured default")}) — {knob.Description}");
                return;
            }

            if (arguments.Count > 2)
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (arguments.Get(1) == "reset")
            {
                var row = rows.FirstOrDefault(item => item.Key == knob.Name);
                if (row is not null)
                {
                    context.DbContext.GuildLlmChatSettings.Remove(row);
                    await context.DbContext.SaveChangesAsync();
                }
                await message.Channel.SendMessageAsync($"`{knob.Name}` reset — the configured default applies again ({knob.Format(knob.Get(configured))}).");
                return;
            }

            if (knob.Parse(arguments.Get(1)) is not { } value)
            {
                await message.Channel.SendMessageAsync($"'{arguments.Get(1)}' is not valid for `{knob.Name}` — {knob.Description} Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            var existing = rows.FirstOrDefault(item => item.Key == knob.Name);
            if (existing is null)
            {
                existing = new DatabaseContext.GuildLlmChatSetting { GuildId = guildId, Key = knob.Name };
                context.DbContext.GuildLlmChatSettings.Add(existing);
            }
            existing.Value = knob.Format(value);
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"`{knob.Name}` set to {knob.Format(value)} for this server — applies from the next message.");
        }
    }
}
