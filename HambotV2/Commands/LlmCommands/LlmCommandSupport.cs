using HambotV2.Llm;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>Shared bits of the LLM commands: the not-configured reply and surface parsing/labels.</summary>
    internal static class LlmCommandSupport
    {
        public const string NotConfigured = "LLM features are not configured on this installation.";

        public static bool TryParseSurface(string? name, out LlmSurface surface, bool includeChat = false, bool includeDot = false)
        {
            switch (name)
            {
                case "presence":
                    surface = LlmSurface.Presence;
                    return true;
                case "bio":
                    surface = LlmSurface.Bio;
                    return true;
                case "chat" when includeChat:
                    surface = LlmSurface.Chat;
                    return true;
                case "assist" when includeDot:
                    surface = LlmSurface.Assist;
                    return true;
                default:
                    surface = default;
                    return false;
            }
        }

        public static string SurfaceLabel(LlmSurface surface) => surface switch
        {
            LlmSurface.Presence => "Presence",
            LlmSurface.Chat => "Chat",
            LlmSurface.Assist => "Assist",
            _ => "Bio"
        };

        /// <summary>
        /// Parses the comma-separated keyword list of the keyword add/remove commands: entries are
        /// trimmed and lowercased, empty entries and duplicates dropped. Null when nothing remains.
        /// Commas separate entries, so a keyword cannot contain a comma; multi-word keywords are fine.
        /// </summary>
        public static List<string>? ParseKeywordList(string? joined)
        {
            if (joined is null)
                return null;

            List<string> keywords = joined
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(keyword => string.Join(' ', keyword.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant())
                .Distinct()
                .ToList();
            return keywords.Count > 0 ? keywords : null;
        }
    }
}
