using System.Text.RegularExpressions;
using Discord;

namespace HambotV2.ReactionHighscores
{
    /// <summary>
    /// The stored key of a tracked emoji: the unicode emoji string itself, or the custom emoji's id as a
    /// string. Custom emojis are recognized in the <c>&lt;a?:name:id&gt;</c> mention form; anything else is
    /// treated as a unicode emoji and must contain at least one non-ASCII character and no whitespace.
    /// </summary>
    internal static partial class ReactionEmojiKey
    {
        [GeneratedRegex(@"^<a?:[A-Za-z0-9_]{2,32}:(\d{17,20})>$")]
        private static partial Regex CustomEmojiMention();

        /// <summary>
        /// The key of a reaction's emote: the custom emoji's mention form (<c>&lt;:name:id&gt;</c>, which is
        /// also how it renders in a post), otherwise the unicode name — so the key doubles as the display form.
        /// </summary>
        public static string FromEmote(IEmote emote) => emote is Emote custom ? custom.ToString() : emote.Name;

        /// <summary>Whether the key is a custom-emoji mention form (<c>&lt;:name:id&gt;</c>) rather than a unicode emoji.</summary>
        public static bool IsCustomEmojiMention(string key) => key.StartsWith('<');

        /// <summary>The emote for a key: parsed from the mention form for custom emojis, an <see cref="Emoji"/> otherwise.</summary>
        public static IEmote ToEmote(string key) => IsCustomEmojiMention(key) ? Emote.Parse(key) : new Emoji(key);

        /// <summary>The emoji id of a custom-emoji mention key.</summary>
        public static ulong CustomEmojiId(string key) => ulong.Parse(key.Split(':')[2].TrimEnd('>'));

        /// <summary>
        /// Parses a <c>!reactiontrack</c> token into a key: a custom-emoji mention is kept verbatim (it may belong
        /// to another server — nitro users can use those), anything else must be a unicode emoji.
        /// </summary>
        public static bool TryParse(string? token, out string emojiKey)
        {
            emojiKey = string.Empty;
            if (string.IsNullOrWhiteSpace(token))
                return false;

            if (CustomEmojiMention().IsMatch(token))
            {
                emojiKey = token;
                return true;
            }

            if (token.Any(char.IsWhiteSpace) || !token.Any(c => c > 127))
                return false;

            emojiKey = token;
            return true;
        }
    }
}
