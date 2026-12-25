namespace HambotV2.Commands
{
    /// <summary>
    /// Shared argument parsing for commands: the message is split on whitespace runs and the identifier+command token is dropped, so index 0 is the first argument; quoting is not supported.
    /// </summary>
    internal sealed class CommandArguments
    {
        private readonly string _content;
        private readonly string[] _tokens;

        private CommandArguments(string content, string[] tokens)
        {
            _content = content;
            _tokens = tokens;
        }

        /// <summary>Number of arguments after the command token.</summary>
        public int Count => _tokens.Length;

        /// <summary>
        /// Parses the full message as received; the identifier+command token is stripped.
        /// </summary>
        public static CommandArguments Parse(string content)
        {
            string[] tokens = content.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return new CommandArguments(content, tokens.Length > 1 ? tokens[1..] : Array.Empty<string>());
        }

        public string? Get(int index)
        {
            return (uint)index < (uint)_tokens.Length ? _tokens[index] : null;
        }

        /// <summary>
        /// The arguments from <paramref name="index"/> to the end joined with single spaces, or null when absent.
        /// </summary>
        public string? GetJoined(int index)
        {
            return (uint)index < (uint)_tokens.Length ? string.Join(' ', _tokens[index..]) : null;
        }

        /// <summary>
        /// The raw argument text from the first argument onward, with whitespace runs and line breaks preserved verbatim (unlike <see cref="GetJoined"/>); trimmed at both ends, null when there are no arguments.
        /// </summary>
        public string? GetRaw() => GetRawFrom(0);

        /// <summary>
        /// The raw text from the argument at <paramref name="index"/> onward, with the same verbatim-whitespace rules as <see cref="GetRaw"/>; null when no argument exists at that index.
        /// </summary>
        public string? GetRawFrom(int index)
        {
            int position = 0;

            // Skip the identifier+command token plus `index` argument tokens and the whitespace runs between them — Split(' ') alone would eat newline separators.
            for (int token = 0; token <= index; token++)
            {
                while (position < _content.Length && char.IsWhiteSpace(_content[position]))
                    position++;
                while (position < _content.Length && !char.IsWhiteSpace(_content[position]))
                    position++;
            }
            while (position < _content.Length && char.IsWhiteSpace(_content[position]))
                position++;

            string remainder = _content[position..].TrimEnd();
            return remainder.Length == 0 ? null : remainder;
        }

        public bool TryGetString(int index, out string value)
        {
            string? token = Get(index);
            value = token ?? string.Empty;
            return token != null;
        }

        public bool TryGetInt(int index, out int value)
        {
            value = 0;
            return int.TryParse(Get(index), out value);
        }

        /// <summary>
        /// Parses the argument as a Discord user id, accepting raw ids and mentions (<c>&lt;@id&gt;</c> / <c>&lt;@!id&gt;</c>).
        /// </summary>
        public bool TryGetDiscordUserId(int index, out ulong discordId)
        {
            return DiscordUserId.TryParse(Get(index) ?? string.Empty, out discordId);
        }

        /// <summary>
        /// Parses the argument as a Discord channel id, accepting raw ids and mentions (<c>&lt;#id&gt;</c>).
        /// </summary>
        public bool TryGetDiscordChannelId(int index, out ulong channelId)
        {
            return DiscordChannelId.TryParse(Get(index), out channelId);
        }
    }
}
