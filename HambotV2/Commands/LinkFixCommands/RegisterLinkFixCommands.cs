using HambotV2.LinkFix;

namespace HambotV2.Commands.LinkFixCommands
{
    /// <summary>
    /// Registers the link-repost commands; <c>linkfixmap</c> takes the mapping store from the registration chain (null keeps the registry usable in tests).
    /// </summary>
    internal static class RegisterLinkFixCommands
    {
        public static void RegisterCommands(ICommandService commandService, ILinkMappingStore? mappingStore = null, LinkFixSettings? settings = null)
        {
            commandService.RegisterCommand("linkfix", new LinkFixCommand());
            commandService.RegisterCommand("linkfixmap", new LinkFixMapCommand(mappingStore, settings));
        }
    }
}
