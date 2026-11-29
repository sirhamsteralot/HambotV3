using HambotV2.Connections;
using HambotV2.Llm;

namespace HambotV2.Commands.LlmCommands
{
    /// <summary>
    /// Registers the fourteen LLM commands: the bot-owner controls — <c>llmstatus</c>,
    /// <c>llmswitch</c>, <c>llmupdate</c>, <c>llminterval</c> — and the admin-tier settings —
    /// <c>model</c>, <c>persona</c>, <c>llmcontext</c>, <c>llmchannels</c>, plus the participation
    /// commands <c>llmreply</c>, <c>llmreplycap</c>, <c>llmkeywords</c>, <c>llmkeywordadd</c>,
    /// <c>llmkeywordremove</c>, and the server-owner-tier <c>llmparticipation</c>. Each
    /// declares its own default tier, so the pipeline enforces them directly. All are registered
    /// even without an <c>Llm:ApiKey</c>: the gate-dependent ones then report "not configured"
    /// while <c>persona</c>/<c>llmcontext</c>/<c>llmchannels</c>/<c>llmreply</c>/<c>llmreplycap</c>/<c>llmkeywords</c>/<c>llmkeywordadd</c>/<c>llmkeywordremove</c>/<c>llmparticipation</c>
    /// still work.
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
