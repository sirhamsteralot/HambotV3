namespace HambotV2.Commands
{
    /// <summary>
    /// Result of handling one command message, recorded in the structured audit log; exactly one outcome is logged per message that reaches the command pipeline.
    /// </summary>
    internal enum CommandOutcome
    {
        Executed,

        /// <summary>The command was resolved but the user's effective tier was insufficient.</summary>
        DeniedPermission,

        UnknownCommand,

        /// <summary>The message was identifier-only (e.g. a bare "!") and is ignored silently.</summary>
        Ignored,

        /// <summary>The command exists but the user is on cooldown.</summary>
        Throttled,

        /// <summary>The pipeline caught an exception; the user got the generic error reply.</summary>
        Failed,

        /// <summary>The command was declined because a backup restore is in progress.</summary>
        MaintenanceMode,

        /// <summary>The invocation was dropped because the user is banned from the bot in this guild.</summary>
        Banned,
    }
}
