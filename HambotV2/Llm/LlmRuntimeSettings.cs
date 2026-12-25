using HambotV2.Connections;

namespace HambotV2.Llm
{
    /// <summary>
    /// The runtime LLM model overrides persisted in <c>BotSetting</c> and their resolution: the runtime override (<c>!model</c>) → the <c>Llm:Model</c> configuration → the shipped default; a surface refines it with its own runtime override and <c>Llm:…:Model</c> configuration first — the most specific layer wins.
    /// </summary>
    internal static class LlmRuntimeSettings
    {
        /// <summary>The <c>BotSetting</c> key holding the global runtime model override.</summary>
        public const string ModelKey = "LlmModel";

        /// <summary>The <c>BotSetting</c> key holding a surface's runtime model override.</summary>
        public static string SurfaceModelKey(LlmSurface surface) => surface switch
        {
            LlmSurface.Chat => "LlmModelChat",
            LlmSurface.Presence => "LlmModelPresence",
            _ => "LlmModelBio"
        };

        public static string ResolveModel(IDatabaseContext? database, LlmSettings settings)
        {
            return ResolveModelWithLayer(database, settings).Model;
        }

        public static string ResolveModel(IDatabaseContext? database, LlmSettings settings, LlmSurface surface)
        {
            return ResolveModelWithLayer(database, settings, surface).Model;
        }

        public static (string Model, string Layer) ResolveModelWithLayer(IDatabaseContext? database, LlmSettings settings) =>
            LayeredBotSettingResolver.Resolve(database, ModelKey, "runtime override (!model)",
                // A configured model equal to the shipped default counts as the default layer.
                settings.Model != LlmSettings.DefaultModel ? settings.Model : null,
                "Llm:Model configuration", LlmSettings.DefaultModel);

        public static (string Model, string Layer) ResolveModelWithLayer(IDatabaseContext? database, LlmSettings settings, LlmSurface surface)
        {
            string token = LlmSurfaces.Token(surface);
            string? surfaceOverride = BotSettingOverride.Get(database, SurfaceModelKey(surface));
            if (!string.IsNullOrWhiteSpace(surfaceOverride))
                return (surfaceOverride, $"runtime override (!model {token})");

            if (settings.SurfaceModel(surface) is { Length: > 0 } surfaceConfigured)
                return (surfaceConfigured, $"{LlmSurfaces.ConfigKey(surface)} configuration");

            return ResolveModelWithLayer(database, settings);
        }
    }

    /// <summary>Resolves the effective LLM model per surface for each model call (runtime overrides win without a restart).</summary>
    internal interface ILlmModelResolver
    {
        string Resolve(LlmSurface surface);
    }

    internal sealed class LlmModelResolver : ILlmModelResolver
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly LlmSettings _settings;

        public LlmModelResolver(IServiceScopeFactory scopeFactory, LlmSettings settings)
        {
            _scopeFactory = scopeFactory;
            _settings = settings;
        }

        public string Resolve(LlmSurface surface)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
            return LlmRuntimeSettings.ResolveModel(database, _settings, surface);
        }
    }
}
