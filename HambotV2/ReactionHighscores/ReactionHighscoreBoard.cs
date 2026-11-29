namespace HambotV2.ReactionHighscores
{
    /// <summary>One ranked board entry: a message's peak for one tracked emoji.</summary>
    internal sealed record BoardEntry(ulong MessageId, ulong ChannelId, ulong AuthorId, int Peak);

    /// <summary>
    /// The pure renderers for the highscore surfaces: the announcement post and the boards (on-demand and
    /// permanent) share the entry line — rank, jump link, author as plain text, peak. Jump links are computed
    /// here from the stored ids, so no Discord re-fetch is needed; authors are resolved by the caller through
    /// the gateway seam and passed in as plain text (never a mention — sends use <c>AllowedMentions.None</c>).
    /// </summary>
    internal static class ReactionHighscoreBoard
    {
        public static string JumpLink(ulong guildId, ulong channelId, ulong messageId) =>
            $"https://discord.com/channels/{guildId}/{channelId}/{messageId}";

        /// <summary>The announcement post for a message that took the lead: emoji, peak, jump link, author.</summary>
        public static string RenderAnnouncement(string emojiDisplay, int peak, ulong guildId, ulong channelId, ulong messageId, string authorName) =>
            $"{emojiDisplay} New highscore: **{peak}** — {JumpLink(guildId, channelId, messageId)} by {authorName}";

        /// <summary>One board section per tracked emoji group: the top entries by peak, ranked. The display emoji is the group's canonical key when it renders in the posting guild, else the best alias.</summary>
        public static string RenderBoard(ulong guildId, IReadOnlyList<(string Canonical, string Display)> groups, IReadOnlyDictionary<string, IReadOnlyList<BoardEntry>> entriesByEmoji, Func<ulong, string> authorName, int topCount) =>
            string.Join("\n", groups.Select(group =>
            {
                string header = $"**{group.Display} highscores**";
                IReadOnlyList<BoardEntry> entries = entriesByEmoji.TryGetValue(group.Canonical, out IReadOnlyList<BoardEntry>? list) ? list : [];
                if (entries.Count == 0)
                    return $"{header}\nNo scores yet.";

                var lines = entries.Take(topCount).Select((entry, index) =>
                    $"{index + 1}. **{entry.Peak}** — {JumpLink(guildId, entry.ChannelId, entry.MessageId)} by {authorName(entry.AuthorId)}");
                return $"{header}\n{string.Join('\n', lines)}";
            }));
    }
}
