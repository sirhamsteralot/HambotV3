using HambotV2.Llm;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// Registers the personal-dot commands (§3.26): the bot-owner access controls
    /// (<c>dotallow</c>, <c>dotrevoke</c>, <c>dotconnector</c>) and the user-facing commands
    /// (<c>dot</c>, <c>dotmemory</c>, <c>dotpersona</c>, <c>dotreadonly</c>, <c>dotdigest</c>,
    /// <c>dotwatch</c>, <c>dotexport</c>, <c>dotdelete</c>). All are registered even without an
    /// <c>Llm:ApiKey</c>: the gate-dependent ones then report inactive.
    /// </summary>
    internal static class RegisterDotCommands
    {
        public static void RegisterCommands(ICommandService commandService)
        {
            commandService.RegisterCommand("dotallow", new DotAllowCommand());
            commandService.RegisterCommand("dotrevoke", new DotRevokeCommand());
            commandService.RegisterCommand("dot", new DotCommand());
            commandService.RegisterCommand("dotmemory", new DotMemoryCommand());
            commandService.RegisterCommand("dotpersona", new DotPersonaCommand());
            commandService.RegisterCommand("dotreadonly", new DotReadOnlyCommand());
            commandService.RegisterCommand("dotdigest", new DotDigestCommand());
            commandService.RegisterCommand("dotwatch", new DotWatchCommand());
            commandService.RegisterCommand("dotexport", new DotExportCommand());
            commandService.RegisterCommand("dotdelete", new DotDeleteCommand());
            commandService.RegisterCommand("dotconnector", new DotConnectorCommand());
        }
    }
}
