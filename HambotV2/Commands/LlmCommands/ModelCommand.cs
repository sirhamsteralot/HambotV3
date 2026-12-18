using Discord;

using HambotV2.Llm;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// The LLM model: no args shows the effective model per surface and which layer supplied it,
    /// <c>list</c> shows the provider's available model ids, <c>&lt;name&gt;</c> sets the global
    /// runtime override, <c>clear</c> removes it, and <c>&lt;chat|presence|bio&gt;</c> scopes the
    /// show/set/clear to one surface (persisted, validated against the provider's list).
    /// Admin tier, DM-usable.
    /// </summary>
    internal sealed class ModelCommand : ICommand
    {
        private const int MaxListedModels = 25;

        private readonly ILlmGate? _gate;
        private readonly LlmSettings? _settings;

        public ModelCommand(ILlmGate? gate = null, LlmSettings? settings = null)
        {
            _gate = gate;
            _settings = settings;
        }

        public string Name => "model";
        public string Description => "Shows, lists, sets, or clears the LLM model override (global or per surface: chat/presence/bio/dot)";
        public string Usage => "model [list|clear|<name>|<chat|presence|bio|dot> [clear|<name>]]";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.Llm;

        /// <summary>Slash surface: the operation stays free-form, parsing as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Omit to show, or: list, clear, <name>, <surface>, <surface> clear, <surface> <name>");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (_gate is null)
            {
                await message.Channel.SendMessageAsync(LlmCommandSupport.NotConfigured);
                return;
            }

            var settings = _settings ?? new LlmSettings();
            var arguments = CommandArguments.Parse(message.Content);
            string? first = arguments.Get(0);

            if (first is null)
            {
                (string model, string layer) = LlmRuntimeSettings.ResolveModelWithLayer(context.DbContext, settings);
                string perSurface = string.Join(", ", LlmSurfaces.All.Select(surface =>
                {
                    (string surfaceModel, string surfaceLayer) = LlmRuntimeSettings.ResolveModelWithLayer(context.DbContext, settings, surface);
                    return $"{LlmSurfaces.Token(surface)}={surfaceModel} ({surfaceLayer})";
                }));
                await message.Channel.SendMessageAsync($"LLM model: {model} ({layer})\nPer surface: {perSurface}");
                return;
            }

            if (first == "list")
            {
                await SendModelListAsync(message);
                return;
            }

            if (first == "clear" && arguments.Count == 1)
            {
                await BotSettingOverride.ClearAsync(context.DbContext, LlmRuntimeSettings.ModelKey);
                await message.Channel.SendMessageAsync("Model override cleared — the Llm:Model configuration or the shipped default applies again.");
                return;
            }

            // A surface token scopes the operation to that surface; anything else is a model name for the global override.
            if (LlmCommandSupport.TryParseSurface(first, out LlmSurface surface, includeChat: true, includeDot: true))
            {
                string label = LlmCommandSupport.SurfaceLabel(surface);

                if (arguments.Count == 1)
                {
                    (string surfaceModel, string surfaceLayer) = LlmRuntimeSettings.ResolveModelWithLayer(context.DbContext, settings, surface);
                    await message.Channel.SendMessageAsync($"{label} model: {surfaceModel} ({surfaceLayer})");
                    return;
                }

                if (arguments.Get(1) == "clear" && arguments.Count == 2)
                {
                    await BotSettingOverride.ClearAsync(context.DbContext, LlmRuntimeSettings.SurfaceModelKey(surface));
                    await message.Channel.SendMessageAsync($"{label} model override cleared — the {LlmSurfaces.ConfigKey(surface)} configuration or the global chain applies again.");
                    return;
                }

                string? surfaceName = arguments.GetJoined(1);
                if (string.IsNullOrWhiteSpace(surfaceName))
                {
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
                }

                await TryValidateAndSetAsync(message, context, surfaceName, LlmRuntimeSettings.SurfaceModelKey(surface),
                    $"{label} model override set to '{{name}}' — applies from the next {LlmSurfaces.Token(surface)} model call.");
                return;
            }

            string? name = arguments.GetJoined(0);
            if (string.IsNullOrWhiteSpace(name))
            {
                await message.Channel.SendMessageAsync($"The model name must not be empty. Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            await TryValidateAndSetAsync(message, context, name, LlmRuntimeSettings.ModelKey,
                "LLM model override set to '{name}' — applies from the next model call.");
        }

        /// <summary>Validates the model name against the provider's list and persists the override; returns false (and replies) when nothing was changed.</summary>
        private async Task<bool> TryValidateAndSetAsync(IMessage message, ICommandContext context, string name, string key, string successTemplate)
        {
            IReadOnlyList<string>? available = await _gate!.ListModelsAsync("models");
            if (available is null)
            {
                await message.Channel.SendMessageAsync("Could not reach the model list (LLM inactive, kill switch on, budget exhausted, or API error). Nothing was changed.");
                return false;
            }

            if (!available.Contains(name))
            {
                await message.Channel.SendMessageAsync($"Unknown model '{name}'. Use {context.CommandIdentifier}model list to see the available models.");
                return false;
            }

            await BotSettingOverride.SetAsync(context.DbContext, key, name);
            await message.Channel.SendMessageAsync(successTemplate.Replace("{name}", name));
            return true;
        }

        private async Task SendModelListAsync(IMessage message)
        {
            IReadOnlyList<string>? models = await _gate!.ListModelsAsync("models");
            if (models is null)
            {
                await message.Channel.SendMessageAsync("Could not reach the model list (LLM inactive, kill switch on, budget exhausted, or API error).");
                return;
            }

            if (models.Count == 0)
            {
                await message.Channel.SendMessageAsync("The provider returned no models.");
                return;
            }

            string listed = string.Join(", ", models.Take(MaxListedModels));
            await message.Channel.SendMessageAsync(models.Count > MaxListedModels
                ? $"Available models ({models.Count}): {listed}, +{models.Count - MaxListedModels} more"
                : $"Available models ({models.Count}): {listed}");
        }
    }
}
