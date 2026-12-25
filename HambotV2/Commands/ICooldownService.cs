using HambotV2.Connections;

namespace HambotV2.Commands
{
    internal interface ICooldownService
    {
        /// <summary>
        /// Decides whether the invocation may run and records its timestamp; the window uses the guarded effective tier from the permission check (so permission lookups cannot bypass the throttle), and a null <paramref name="guildId"/> (a DM) throttles under the sentinel guild id 0 so DM throttles never collide with a guild's.
        /// </summary>
        CooldownCheck TryBeginInvocation(ulong? guildId, ulong userId, string commandName, int userEffectiveTier, IDatabaseContext database);
    }

    /// <summary>
    /// Either the invocation is allowed (and its timestamp was recorded) or it is throttled, with <see cref="RemainingWait"/> naming how long the user must wait.
    /// </summary>
    internal readonly record struct CooldownCheck(bool IsAllowed, TimeSpan RemainingWait)
    {
        public static CooldownCheck Allowed { get; } = new(true, TimeSpan.Zero);
    }
}
