using HambotV2.Connections;
using HambotV2.Llm;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// Registers the LLM commands; all are registered even without an <c>Llm:ApiKey</c> — the gate-dependent ones then report "not configured" while the settings and participation commands still work.
    /// </summary>
    internal static class RegisterLlmCommands
    {
        public static void RegisterCommands(ICommandService commandService, ILlmGate? llmGate = null, LlmSettings? llmSettings = null, ILlmUpdateService? llmUpdates = null, LlmRuntimeOptions? runtimeOptions = null, IGuildChannelLookup? guildChannels = null)
        {
            commandService.RegisterCommand("llmstatus", new LlmStatusCommand(llmGate, llmSettings, runtimeOptions));
            commandService.RegisterCommand("llmswitch", new LlmSwitchCommand(llmGate));
            commandService.RegisterCommand("llmupdate", new LlmUpdateCommand(llmUpdates));
            commandService.RegisterCommand("llminterval", new LlmIntervalCommand(runtimeOptions));
            commandService.RegisterCommand("model", new ModelCommand(llmGate, llmSettings));
            commandService.RegisterCommand("persona", new PersonaCommand(llmSettings));
            commandService.RegisterCommand("llmcontext", new LlmContextCommand());
            commandService.RegisterCommand("llmchannels", new LlmChannelsCommand(guildChannels));
            commandService.RegisterCommand("llmreply", new LlmReplyCommand());
            commandService.RegisterCommand("llmreplycap", new LlmReplyCapCommand(llmSettings));
            commandService.RegisterCommand("llmkeywords", new LlmKeywordsCommand());
            commandService.RegisterCommand("llmkeywordadd", new LlmKeywordAddCommand());
            commandService.RegisterCommand("llmkeywordremove", new LlmKeywordRemoveCommand());
            commandService.RegisterCommand("llmparticipation", new LlmParticipationCommand(llmSettings));
        }
    }
}
