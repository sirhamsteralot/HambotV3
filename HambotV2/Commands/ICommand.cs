using Discord;
using HambotV2.SlashCommands;

namespace HambotV2.Commands
{
    internal interface ICommand
    {
        /// <summary>Registry key; must be lowercase (lookup lowercases input).</summary>
        string Name { get; }

        /// <summary>One-line summary shown in the !help list.</summary>
        string Description { get; }

        /// <summary>Argument summary without the command identifier, e.g. <c>userpermission &lt;user&gt; [tier]</c>.</summary>
        string Usage { get; }

        /// <summary>Required permission tier when no CommandMetaData override exists in the database.</summary>
        int DefaultPermissionTier { get; }

        /// <summary>The group the command is listed under in the help list; presentation-only.</summary>
        CommandCategory Category { get; }

        /// <summary>
        /// Null (the default) keeps the command text-only; an instance opts into the slash surface. Only administrative/configuration, invoker-scoped, and read-only community commands declare one.
        /// </summary>
        ApplicationCommandDeclaration? ApplicationCommand => null;

        Task ExecuteCommand(IMessage message, ICommandContext context);
    }
}
