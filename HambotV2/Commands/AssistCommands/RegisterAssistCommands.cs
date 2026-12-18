using HambotV2.Llm;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Registers the personal-assist commands (§3.26): the bot-owner access controls
    /// (<c>dotallow</c>, <c>dotrevoke</c>, <c>dotconnector</c>) and the user-facing commands
    /// (<c>assist</c>, <c>dotmemory</c>, <c>dotpersona</c>, <c>dotreadonly</c>, <c>dotdigest</c>,
    /// <c>dotwatch</c>, <c>dotexport</c>, <c>dotdelete</c>). All are registered even without an
    /// <c>Llm:ApiKey</c>: the gate-dependent ones then report inactive.
    /// </summary>
    internal static class RegisterAssistCommands
    {
        public static void RegisterCommands(ICommandService commandService)
        {
            commandService.RegisterCommand("assistallow", new AssistAllowCommand());
            commandService.RegisterCommand("assistrevoke", new AssistRevokeCommand());
            commandService.RegisterCommand("assist", new AssistCommand());
            commandService.RegisterCommand("assistmemory", new AssistMemoryCommand());
            commandService.RegisterCommand("assistpersona", new AssistPersonaCommand());
            commandService.RegisterCommand("assistreadonly", new AssistReadOnlyCommand());
            commandService.RegisterCommand("assistdigest", new AssistDigestCommand());
            commandService.RegisterCommand("assistwatch", new AssistWatchCommand());
            commandService.RegisterCommand("assistexport", new AssistExportCommand());
            commandService.RegisterCommand("assistdelete", new AssistDeleteCommand());
            commandService.RegisterCommand("assistconnector", new AssistConnectorCommand());
        }
    }
}
