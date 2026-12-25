using HambotV2.Connections;

namespace HambotV2.Llm
{
    /// <summary>
    /// The layered resolution behind every <c>BotSetting</c>-backed override: runtime override → configuration value → shipped default, reporting the supplying layer; blank values fall through to the next layer.
    /// </summary>
    internal static class LayeredBotSettingResolver
    {
        public static (string Value, string Layer) Resolve(
            IDatabaseContext? database,
            string overrideKey,
            string overrideLayer,
            string? configuredValue,
            string configuredLayer,
            string defaultValue)
        {
            string? runtimeOverride = BotSettingOverride.Get(database, overrideKey);
            if (!string.IsNullOrWhiteSpace(runtimeOverride))
                return (runtimeOverride, overrideLayer);

            if (!string.IsNullOrWhiteSpace(configuredValue))
                return (configuredValue, configuredLayer);

            return (defaultValue, "shipped default");
        }
    }
}
