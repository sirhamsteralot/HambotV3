namespace HambotV2.LinkFix
{
    /// <summary>
    /// The only place a mirror host is written in code; the short or opaque shapes (<c>redd.it/&lt;id&gt;</c>, <c>t.co/…</c>, <c>x.com/i/…</c>) and the equivalent mirrors are deliberately absent — an operator repoints or adds a row with <c>!linkfixmap</c>.
    /// </summary>
    internal static class LinkMappingDefaults
    {
        public static IReadOnlyList<LinkMappingEntry> Entries { get; } =
        [
            new LinkMappingEntry("x.com", "fxtwitter.com", LinkPathShape.XStatus, LinkMappingLayer.ShippedDefault),
            new LinkMappingEntry("twitter.com", "fxtwitter.com", LinkPathShape.XStatus, LinkMappingLayer.ShippedDefault),
            new LinkMappingEntry("reddit.com", "redditez.com", LinkPathShape.RedditThread, LinkMappingLayer.ShippedDefault)
        ];

        public static bool TryGetEntry(string originHost, out LinkMappingEntry entry)
        {
            foreach (LinkMappingEntry candidate in Entries)
            {
                if (string.Equals(candidate.OriginHost, originHost, StringComparison.OrdinalIgnoreCase))
                {
                    entry = candidate;
                    return true;
                }
            }

            entry = null!;
            return false;
        }
    }
}
