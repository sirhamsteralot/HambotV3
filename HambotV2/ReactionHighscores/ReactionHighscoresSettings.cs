namespace HambotV2.ReactionHighscores
{
    /// <summary>
    /// The bounds from the optional <c>ReactionHighscores</c> configuration section; a null or invalid entry degrades to the shipped default instead of breaking the feature. The announcement/board channels and the tracked/excluded sets are runtime state, never config.
    /// </summary>
    internal sealed record ReactionHighscoresSettings
    {
        internal const int DefaultMaxTrackedEmojisPerGuild = 20;
        internal const int DefaultMaxExcludedMessagesPerGuild = 100;
        internal const int DefaultTopCount = 10;
        internal const int DefaultBoardTopCount = 5;
        internal const int DefaultPostEditMinIntervalSeconds = 30;

        public int MaxTrackedEmojisPerGuild { get; init; } = DefaultMaxTrackedEmojisPerGuild;

        public int MaxExcludedMessagesPerGuild { get; init; } = DefaultMaxExcludedMessagesPerGuild;

        /// <summary>Default and cap of the on-demand board's top N.</summary>
        public int TopCount { get; init; } = DefaultTopCount;

        /// <summary>Entries per tracked emoji on the permanent board post.</summary>
        public int BoardTopCount { get; init; } = DefaultBoardTopCount;

        /// <summary>Minimum interval between two edits of one bot-maintained post; edits due inside it are deferred and coalesced.</summary>
        public TimeSpan PostEditMinInterval { get; init; } = TimeSpan.FromSeconds(DefaultPostEditMinIntervalSeconds);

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

            return new ReactionHighscoresSettings
            {
                MaxTrackedEmojisPerGuild = maxTracked,
                MaxExcludedMessagesPerGuild = maxExcluded,
                TopCount = topCount,
                BoardTopCount = boardTopCount,
                PostEditMinInterval = TimeSpan.FromSeconds(postEditSeconds)
            };
        }
    }
}
