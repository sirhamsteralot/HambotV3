namespace HambotV2.Commands
{
    /// <summary>
    /// Shared command-message parsing (rules also in docs/software-design.md §3.2): the identifier is matched case-sensitively as an exact prefix of the trimmed message; the command name immediately follows it and runs to the next whitespace, lowercased.
    /// </summary>
    internal static class CommandParsing
    {
        /// <summary>
        /// Extracts the lowercased command name; returns false for non-commands, identifier-only messages (a bare "!"), empty input, and spaced spellings — the name must immediately follow the identifier, so "! quote" is not the "quote" command.
        /// </summary>
        public static bool TryGetCommandName(string content, string identifier, out string commandName)
        {
            commandName = string.Empty;

            if (string.IsNullOrWhiteSpace(content) || string.IsNullOrEmpty(identifier))
                return false;

            string trimmed = content.Trim();
            if (!trimmed.StartsWith(identifier, StringComparison.Ordinal))
                return false;

            if (trimmed.Length == identifier.Length || char.IsWhiteSpace(trimmed[identifier.Length]))
                return false;

            commandName = trimmed.Substring(identifier.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
            return commandName.Length > 0;
        }

        /// <summary>True when the message is the command identifier (plus whitespace) only; such messages are ignored silently instead of being answered like unknown commands.</summary>
        public static bool IsIdentifierOnly(string content, string identifier)
        {
            if (string.IsNullOrWhiteSpace(content) || string.IsNullOrEmpty(identifier))
                return false;

            string trimmed = content.Trim();
            return trimmed.StartsWith(identifier, StringComparison.Ordinal)
                && trimmed.Substring(identifier.Length).Trim().Length == 0;
        }
    }
}
