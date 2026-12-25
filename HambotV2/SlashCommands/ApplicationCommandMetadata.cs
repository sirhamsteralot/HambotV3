namespace HambotV2.SlashCommands
{
    /// <summary>
    /// Text and Integer map to their text-surface tokens verbatim; User and Channel map to the mention forms (<c>&lt;@id&gt;</c>, <c>&lt;#id&gt;</c>) the argument parsers accept.
    /// </summary>
    internal enum ApplicationCommandOptionKind
    {
        Text,

        Integer,

        User,

        Channel,
    }

    /// <summary>A slash option whose value maps to the command's equivalent text-surface token.</summary>
    /// <param name="Name">The option name shown in Discord's UI (lowercase, 1–32 characters).</param>
    /// <param name="Description">The option description shown in Discord's UI (1–100 characters).</param>
    internal sealed record ApplicationCommandOption(string Name, string Description, ApplicationCommandOptionKind Kind, bool Required = true)
    {
        internal const string FreeFormOptionName = "arguments";

        /// <summary>
        /// The whole argument line as it would follow the text-surface command name, so the invocation maps to the equivalent <c>!&lt;name&gt; &lt;arguments&gt;</c> line.
        /// </summary>
        public static ApplicationCommandOption FreeForm(string description)
        {
            return new ApplicationCommandOption(FreeFormOptionName, description, ApplicationCommandOptionKind.Text, Required: false);
        }
    }

    /// <summary>
    /// Opts a command into the slash surface; the options map an invocation back to its text command line. See docs/software-design.md §3.15.
    /// </summary>
    internal sealed class ApplicationCommandDeclaration
    {
        public static ApplicationCommandDeclaration NoArguments { get; } = new([]);

        public static ApplicationCommandDeclaration FreeForm(string optionDescription)
        {
            return new([ApplicationCommandOption.FreeForm(optionDescription)]);
        }

        public ApplicationCommandDeclaration(IReadOnlyList<ApplicationCommandOption> options)
        {
            Options = options;
        }

        /// <summary>The ordered typed options; Discord requires optional options to come after required ones.</summary>
        public IReadOnlyList<ApplicationCommandOption> Options { get; }
    }
}
