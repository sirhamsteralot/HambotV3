namespace HambotV2.Llm
{
    /// <summary>The result of one LLM-driven surface update (scheduled or manually triggered).</summary>
    internal enum LlmUpdateOutcome
    {
        /// <summary>No API key or a zero budget — no call was attempted.</summary>
        Inactive,
        /// <summary>The kill switch is on or the daily budget is exhausted — no call was attempted.</summary>
        Blocked,
        /// <summary>The call errored — the current state was kept.</summary>
        Failed,
        /// <summary>The model's reply failed validation — the current state was kept.</summary>
        InvalidOutput,
        Applied
    }

    /// <summary>
    /// Manual entry point (<c>!llmupdate</c>); the same instance runs the scheduled jobs, so manual and scheduled runs are serialized.
    /// </summary>
    internal interface ILlmUpdateService
    {
        /// <summary>Runs one update now, regardless of the scheduled-job flags, still through the gate.
        /// <paramref name="guildId"/> scopes chat context to that guild (read only when opted in); null reads no chat.</summary>
        Task<LlmUpdateOutcome> UpdateAsync(LlmSurface surface, ulong? guildId = null, CancellationToken cancellationToken = default);
    }
}
