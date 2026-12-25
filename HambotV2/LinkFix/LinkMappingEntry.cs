namespace HambotV2.LinkFix
{
    /// <summary>The eligibility rule an origin's URLs must satisfy before they are rewritten: each mapping entry names its shape, so the rewriter applies the predicate from the table instead of branching per site; an operator-added origin gets <see cref="Any"/>.</summary>
    internal enum LinkPathShape
    {
        /// <summary>Any path qualifies — operator-added origins, whose site the bot knows nothing about.</summary>
        Any,

        /// <summary>X/Twitter post paths only: <c>/&lt;user&gt;/status/&lt;digits&gt;</c>, never the site's own routes.</summary>
        XStatus,

        /// <summary>Reddit thread paths only: <c>/r/&lt;sub&gt;/comments/&lt;id&gt;/…</c> and the app's share form <c>/r/&lt;sub&gt;/s/&lt;id&gt;</c>, which the mirror resolves itself.</summary>
        RedditThread
    }

    internal enum LinkMappingLayer
    {
        /// <summary>The host shipped in <see cref="LinkMappingDefaults"/>.</summary>
        ShippedDefault,

        /// <summary>The host the bot owner set with <c>!linkfixmap</c>.</summary>
        Runtime
    }

    /// <summary>One effective origin→mirror row; the origin host match is subdomain-tolerant.</summary>
    internal sealed record LinkMappingEntry(string OriginHost, string MirrorHost, LinkPathShape Shape, LinkMappingLayer Layer);
}
