namespace HambotV2.Llm
{
    /// <summary>
    /// The optional <c>Llm:Assist:*</c> configuration section for the personal assist (§3.26).
    /// Absent or invalid entries fall back to the shipped defaults.
    /// </summary>
    internal sealed record AssistSettings
    {
        public const int DefaultContextMessages = 20;
        public const int DefaultMaxContextCharacters = 8000;
        public const int DefaultSummarizationIntervalMinutes = 360;
        public const int DefaultDigestHourUtc = 8;
        public const int DefaultWatchCheckIntervalMinutes = 60;
        public const long DefaultMaxAttachmentBytes = 8L * 1024 * 1024;

        /// <summary>How many recent DM messages are included as conversation context.</summary>
        public int ContextMessages { get; init; } = DefaultContextMessages;

        /// <summary>Cap on the total characters of conversation context included in the prompt.</summary>
        public int MaxContextCharacters { get; init; } = DefaultMaxContextCharacters;

        /// <summary>Interval of the memory-summarization job, in minutes.</summary>
        public int SummarizationIntervalMinutes { get; init; } = DefaultSummarizationIntervalMinutes;

        /// <summary>Default UTC hour (0-23) for the daily digest; per-user override via AssistUserSetting.</summary>
        public int DigestHourUtc { get; init; } = DefaultDigestHourUtc;

        /// <summary>Default re-check interval for web-monitoring watch tasks, in minutes.</summary>
        public int WatchCheckIntervalMinutes { get; init; } = DefaultWatchCheckIntervalMinutes;

        /// <summary>Max bytes downloaded per DM attachment.</summary>
        public long MaxAttachmentBytes { get; init; } = DefaultMaxAttachmentBytes;

        public static AssistSettings FromConfiguration(IConfiguration? configuration)
        {
            return new AssistSettings
            {
                ContextMessages = Int(configuration, "Llm:Assist:ContextMessages", DefaultContextMessages, minimum: 1),
                MaxContextCharacters = Int(configuration, "Llm:Assist:MaxContextCharacters", DefaultMaxContextCharacters, minimum: 1),
                SummarizationIntervalMinutes = Int(configuration, "Llm:Assist:SummarizationIntervalMinutes", DefaultSummarizationIntervalMinutes, minimum: 1),
                DigestHourUtc = Int(configuration, "Llm:Assist:DigestHourUtc", DefaultDigestHourUtc, minimum: 0),
                WatchCheckIntervalMinutes = Int(configuration, "Llm:Assist:WatchCheckIntervalMinutes", DefaultWatchCheckIntervalMinutes, minimum: 1),
                MaxAttachmentBytes = Long(configuration, "Llm:Assist:MaxAttachmentBytes", DefaultMaxAttachmentBytes, minimum: 1)
            };
        }

        private static int Int(IConfiguration? configuration, string key, int defaultValue, int minimum) =>
            int.TryParse(configuration?[key], out int value) && value >= minimum ? value : defaultValue;

        private static long Long(IConfiguration? configuration, string key, long defaultValue, long minimum) =>
            long.TryParse(configuration?[key], out long value) && value >= minimum ? value : defaultValue;
    }
}
