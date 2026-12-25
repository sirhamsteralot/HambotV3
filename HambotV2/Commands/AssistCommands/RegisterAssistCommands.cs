using HambotV2.Llm;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Registers the personal-assist commands (§3.26): the bot-owner access controls
    /// (<c>assistallow</c>, <c>assistrevoke</c>, <c>assistconnector</c>) and the user-facing commands
    /// (<c>assist</c>, <c>assistmemory</c>, <c>assistpersona</c>, <c>assistreadonly</c>, <c>assistdigest</c>,
    /// <c>assistwatch</c>, <c>assistexport</c>, <c>assistdelete</c>). All are registered even without an
    /// <c>Llm:ApiKey</c>: the gate-dependent ones then report inactive.
    /// </summary>
    internal static class RegisterAssistCommands
    {
        public static void RegisterCommands(ICommandService commandService, LlmSettings? llmSettings = null, AssistSettings? assistSettings = null, IAssistConnectorClient? connectorClient = null)
        {
            commandService.RegisterCommand("assistallow", new AssistAllowCommand());
            commandService.RegisterCommand("assistrevoke", new AssistRevokeCommand());
            commandService.RegisterCommand("assist", new AssistCommand());
            commandService.RegisterCommand("assistmemory", new AssistMemoryCommand());
            commandService.RegisterCommand("assistpersona", new AssistPersonaCommand(llmSettings));
            commandService.RegisterCommand("assistreadonly", new AssistReadOnlyCommand());
            commandService.RegisterCommand("assistdigest", new AssistDigestCommand());
            commandService.RegisterCommand("assistwatch", new AssistWatchCommand(assistSettings));
            commandService.RegisterCommand("assistexport", new AssistExportCommand());
            commandService.RegisterCommand("assistdelete", new AssistDeleteCommand());
            commandService.RegisterCommand("assistconnector", new AssistConnectorCommand(connectorClient));
        }
    }
}
