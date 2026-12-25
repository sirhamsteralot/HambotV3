using HambotV2.Connections;
using System.Collections.Concurrent;

namespace HambotV2.Commands
{
    /// <summary>
    /// Per-(guild, user, command) in-memory cooldown; the window resolves from the user's effective tier (guild override, else the global per-tier default, 3 s when unset; 0 disables). Tier 4 is configuration-only, never guild-overridden; DMs key on the sentinel guild id 0.
    /// </summary>
    internal sealed class CooldownService : ICooldownService
    {
        /// <summary>Sentinel guild id for direct-message throttle keys; no real guild has id 0.</summary>
        public const ulong DirectMessageGuildId = 0;

        private const int DefaultWindowSeconds = 3;

        /// <summary>Highest tier configurable per guild; tier 4 (bot owner) is global, configuration-only.</summary>
        private const int HighestGuildConfigurableTier = PermissionTier.Owner;

        private readonly ConcurrentDictionary<CooldownKey, DateTimeOffset> _lastInvocationUtc = new();
        private readonly int?[] _globalWindowSeconds = new int?[PermissionTier.Maximum + 1];
        private readonly TimeProvider _timeProvider;

        public CooldownService(TimeProvider timeProvider, IConfiguration configuration)
        {
            _timeProvider = timeProvider;

            for (int tier = PermissionTier.Minimum; tier <= PermissionTier.Maximum; tier++)
            {
                // Invalid or negative entries count as absent, so a config typo falls back to the default window.
                if (int.TryParse(configuration[$"BotConfiguration:CooldownSecondsByTier:{tier}"], out int seconds) && seconds >= 0)
                    _globalWindowSeconds[tier] = seconds;
            }
        }

        public CooldownCheck TryBeginInvocation(ulong? guildId, ulong userId, string commandName, int userEffectiveTier, IDatabaseContext database)
        {
            int windowSeconds = ResolveWindowSeconds(guildId, userEffectiveTier, database);
            if (windowSeconds <= 0)
                return CooldownCheck.Allowed;

            var key = new CooldownKey(guildId ?? DirectMessageGuildId, userId, commandName);
            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (_lastInvocationUtc.TryGetValue(key, out DateTimeOffset lastInvocation))
            {
                DateTimeOffset windowEnd = lastInvocation + TimeSpan.FromSeconds(windowSeconds);
                if (now < windowEnd)
                    return new CooldownCheck(IsAllowed: false, windowEnd - now);

                // Expired entries are removed opportunistically on next check, keeping the dictionary bounded.
                _lastInvocationUtc.TryRemove(key, out _);
            }

            _lastInvocationUtc[key] = now;
            return CooldownCheck.Allowed;
        }

        private int ResolveWindowSeconds(ulong? guildId, int userEffectiveTier, IDatabaseContext database)
        {
            if (guildId is ulong guild && userEffectiveTier is >= PermissionTier.Minimum and <= HighestGuildConfigurableTier)
            {
                int? guildOverride = database.GuildSettings
                    .FirstOrDefault(setting => setting.GuildId == guild)?
                    .GetCooldownOverride(userEffectiveTier);

                if (guildOverride is int seconds)
                    return seconds;
            }

            return GlobalWindowSeconds(userEffectiveTier);
        }

        private int GlobalWindowSeconds(int tier)
        {
            return tier is >= PermissionTier.Minimum and <= PermissionTier.Maximum
                ? _globalWindowSeconds[tier] ?? DefaultWindowSeconds
                : DefaultWindowSeconds;
        }

        private readonly record struct CooldownKey(ulong GuildId, ulong UserId, string CommandName);
    }
}
