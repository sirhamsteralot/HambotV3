namespace HambotV2.Commands
{
    /// <summary>Discord ids whose tier is implicit rather than stored: the guild owner acts at owner tier in their guild, the configured bot owner at bot-owner tier in every guild. Bundled so permission checks don't grow an id parameter per override source.</summary>
    internal sealed record TierOverrides
    {
        public static TierOverrides None { get; } = new();

        /// <summary>Discord id of the user owning the guild the message came from; null in direct messages.</summary>
        public ulong? GuildOwnerId { get; init; }

        /// <summary>Discord id configured under Permissions:BotOwnerDiscordId; null when unset.</summary>
        public ulong? BotOwnerId { get; init; }

        /// <summary>Discord id granted bot-owner tier for operator-agent virtual invocations (the MCP run_command tool); null otherwise.</summary>
        public ulong? OperatorAgentId { get; init; }

        /// <summary>The tier the operator agent acts at — the guild's per-guild setting, or the lowest tier (everyone) when null.</summary>
        public int? OperatorAgentTier { get; init; }

        public int EffectiveTierOf(ulong userDiscordId, int storedTier)
        {
            if (userDiscordId == OperatorAgentId)
                return OperatorAgentTier ?? PermissionTier.Everyone;

            if (userDiscordId == BotOwnerId)
                return PermissionTier.BotOwner;

            if (userDiscordId == GuildOwnerId)
                return PermissionTier.Owner;

            return storedTier;
        }

        public string? DescribeOverride(ulong userDiscordId, int storedTier)
        {
            if (userDiscordId == OperatorAgentId)
                return storedTier == PermissionTier.BotOwner ? null : "operator agent";

            if (userDiscordId == BotOwnerId)
                return storedTier == PermissionTier.BotOwner ? null : "bot owner";

            if (userDiscordId == GuildOwnerId)
                return storedTier >= PermissionTier.Owner ? null : "guild owner";

            return null;
        }
    }
}
