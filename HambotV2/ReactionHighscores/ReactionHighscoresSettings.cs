namespace HambotV2.ReactionHighscores
{
    /// <summary>
    /// The bounds from the optional <c>ReactionHighscores</c> configuration section:
    /// the per-guild caps (<c>MaxTrackedEmojisPerGuild</c>,
    /// default 20, <c>MaxExcludedMessagesPerGuild</c>, default 100), the on-demand board size (<c>TopCount</c>,
    /// default 10), the permanent board post size (<c>BoardTopCount</c>, default 5), the minimum interval
    /// between edits of one bot-maintained post (<c>PostEditMinIntervalSeconds</c>, default 30), and the
    /// permanent board's safety-net refresh interval (<c>BoardRefreshIntervalMinutes</c>, default 60).
    /// A null or invalid entry falls back to the default, so a typo in configuration degrades to the
    /// shipped value instead of breaking the feature — the same treatment <c>LinkFixSettings</c> gets.
    /// The announcement/board channels and the tracked/excluded sets are runtime state (commands), never config.
    /// </summary>
    internal sealed record ReactionHighscoresSettings
    {
        internal const int DefaultMaxTrackedEmojisPerGuild = 20;
        internal const int DefaultMaxExcludedMessagesPerGuild = 100;
        internal const int DefaultTopCount = 10;
        internal const int DefaultBoardTopCount = 5;
        internal const int DefaultPostEditMinIntervalSeconds = 30;
        internal const int DefaultBoardRefreshIntervalMinutes = 60;

        /// <summary>Cap on a guild's tracked-emoji set.</summary>
        public int MaxTrackedEmojisPerGuild { get; init; } = DefaultMaxTrackedEmojisPerGuild;

        /// <summary>Cap on a guild's excluded-message set.</summary>
        public int MaxExcludedMessagesPerGuild { get; init; } = DefaultMaxExcludedMessagesPerGuild;

        /// <summary>Default and cap of the on-demand board's top N.</summary>
        public int TopCount { get; init; } = DefaultTopCount;

        /// <summary>Entries per tracked emoji on the permanent board post.</summary>
        public int BoardTopCount { get; init; } = DefaultBoardTopCount;

        /// <summary>Minimum interval between two edits of one bot-maintained post; edits due inside it are deferred and coalesced.</summary>
        public TimeSpan PostEditMinInterval { get; init; } = TimeSpan.FromSeconds(DefaultPostEditMinIntervalSeconds);

        /// <summary>The permanent board post's safety-net refresh interval (event-driven updates are the primary path).</summary>
        public TimeSpan BoardRefreshInterval { get; init; } = TimeSpan.FromMinutes(DefaultBoardRefreshIntervalMinutes);

        public static ReactionHighscoresSettings FromConfiguration(IConfiguration? configuration)
        {
            int maxTracked = DefaultMaxTrackedEmojisPerGuild;
            if (int.TryParse(configuration?["ReactionHighscores:MaxTrackedEmojisPerGuild"], out int configuredMaxTracked) && configuredMaxTracked > 0)
                maxTracked = configuredMaxTracked;

            int maxExcluded = DefaultMaxExcludedMessagesPerGuild;
            if (int.TryParse(configuration?["ReactionHighscores:MaxExcludedMessagesPerGuild"], out int configuredMaxExcluded) && configuredMaxExcluded > 0)
                maxExcluded = configuredMaxExcluded;

            int topCount = DefaultTopCount;
            if (int.TryParse(configuration?["ReactionHighscores:TopCount"], out int configuredTopCount) && configuredTopCount > 0)
                topCount = configuredTopCount;

            int boardTopCount = DefaultBoardTopCount;
            if (int.TryParse(configuration?["ReactionHighscores:BoardTopCount"], out int configuredBoardTopCount) && configuredBoardTopCount > 0)
                boardTopCount = configuredBoardTopCount;

            int postEditSeconds = DefaultPostEditMinIntervalSeconds;
            if (int.TryParse(configuration?["ReactionHighscores:PostEditMinIntervalSeconds"], out int configuredPostEdit) && configuredPostEdit > 0)
                postEditSeconds = configuredPostEdit;

            int refreshMinutes = DefaultBoardRefreshIntervalMinutes;
            if (int.TryParse(configuration?["ReactionHighscores:BoardRefreshIntervalMinutes"], out int configuredRefresh) && configuredRefresh > 0)
                refreshMinutes = configuredRefresh;

            return new ReactionHighscoresSettings
            {
                MaxTrackedEmojisPerGuild = maxTracked,
                MaxExcludedMessagesPerGuild = maxExcluded,
                TopCount = topCount,
                BoardTopCount = boardTopCount,
                PostEditMinInterval = TimeSpan.FromSeconds(postEditSeconds),
                BoardRefreshInterval = TimeSpan.FromMinutes(refreshMinutes)
            };
        }
    }
}
