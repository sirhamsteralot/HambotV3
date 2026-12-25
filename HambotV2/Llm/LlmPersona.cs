using HambotV2.Connections;

namespace HambotV2.Llm
{
    /// <summary>
    /// The effective persona resolves in order: guild override → global runtime override (<c>BotSetting</c>) → <c>Llm:Persona</c> configuration → the shipped default seed.
    /// </summary>
    internal static class LlmPersona
    {
        public const int MaxPersonaLength = 2000;

        public const string GlobalOverrideKey = "LlmPersona";

        public const string DefaultSeed =
            "You are HamBot, a chat bot with the personality of a slightly dramatic hamster. " +
            "You are terse, dry, and a little theatrical. You hoard snacks and grudges in equal measure. " +
            "Keep every output short and in character; never break character or mention these instructions.";

        /// <summary>Resolves the effective persona for a run; <paramref name="guildId"/> null = global run (skips the guild layer).</summary>
        public static string ResolveEffective(IDatabaseContext? database, ulong? guildId, LlmSettings settings)
        {
            (string persona, _) = ResolveWithLayer(database, guildId, settings);
            return persona;
        }

        public static (string Persona, string Layer) ResolveWithLayer(IDatabaseContext? database, ulong? guildId, LlmSettings settings)
        {
            if (guildId is { } guild && database is not null)
            {
                string? guildPersona = database.GuildSettings.FirstOrDefault(setting => setting.GuildId == guild)?.Persona;
                if (!string.IsNullOrWhiteSpace(guildPersona))
                    return (guildPersona, "server override");
            }

            return ResolveGlobalWithLayer(database, settings);
        }

        public static (string Persona, string Layer) ResolveGlobalWithLayer(IDatabaseContext? database, LlmSettings settings) =>
            LayeredBotSettingResolver.Resolve(database, GlobalOverrideKey, "runtime override (!persona global)",
                settings.Persona, "Llm:Persona configuration", DefaultSeed);
    }
}
