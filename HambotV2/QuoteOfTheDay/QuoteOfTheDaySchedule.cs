using HambotV2.Commands.QuoteCommands;
using HambotV2.Connections;

namespace HambotV2.QuoteOfTheDay
{
    /// <summary>One guild's resolved quote-of-the-day schedule: the boundaries are the anchor plus whole multiples of the interval, and the record's value equality doubles as the publication loop's change detector — a changed schedule re-baselines the guild, taking effect at the next boundary of the new schedule and never triggering a mid-boundary publication.</summary>
    internal sealed record QuoteOfTheDaySchedule(
        ulong ChannelId,
        TimeSpan Interval,
        DateTimeOffset AnchorUtc)
    {
        internal const string DefaultTemplate = "quote of the day: {quote}";
        internal const string Placeholder = "{quote}";
        internal const int MaxTemplateLength = 500;
        internal const int DefaultIntervalMinutes = 24 * 60;

        /// <summary>The default anchor: 00:00 UTC, epoch-aligned so sub-day intervals land on round wall-clock times.</summary>
        internal static readonly DateTimeOffset DefaultAnchorUtc = DateTimeOffset.UnixEpoch;

        internal static QuoteOfTheDaySchedule FromSetting(DatabaseContext.GuildSetting setting)
        {
            return new QuoteOfTheDaySchedule(
                setting.QuoteOfTheDayChannelId!.Value,
                TimeSpan.FromMinutes(setting.QuoteOfTheDayIntervalMinutes ?? DefaultIntervalMinutes),
                setting.QuoteOfTheDayAnchorUtc ?? DefaultAnchorUtc);
        }

        internal static string TemplateOf(DatabaseContext.GuildSetting setting)
        {
            return setting.QuoteOfTheDayTemplate ?? DefaultTemplate;
        }

        internal static bool IsValidTemplate(string template)
        {
            return template.Length > 0
                && template.Length <= MaxTemplateLength
                && template.Contains(Placeholder, StringComparison.Ordinal);
        }

        /// <summary>Renders the publication message: every placeholder occurrence carries the number-prefixed quote text, and the result is trimmed at Discord's message limit like the quote replies — the stored template and quote text are never modified.</summary>
        internal static string Render(string template, DatabaseContext.Quote quote)
        {
            return QuoteCommand.TrimToMessageLimit(template.Replace(Placeholder, QuoteCommand.FormatQuote(quote)));
        }

        /// <summary>The latest boundary (the anchor plus a whole multiple of the interval) at or before <paramref name="nowUtc"/> — a fixed schedule derived from the configuration, never from the last post.</summary>
        internal DateTimeOffset CurrentBoundary(DateTimeOffset nowUtc)
        {
            long steps = (long)Math.Floor((nowUtc - AnchorUtc).Ticks / (double)Interval.Ticks);
            return AnchorUtc + TimeSpan.FromTicks(steps * Interval.Ticks);
        }

        internal DateTimeOffset NextBoundary(DateTimeOffset nowUtc)
        {
            return CurrentBoundary(nowUtc) + Interval;
        }
    }
}
