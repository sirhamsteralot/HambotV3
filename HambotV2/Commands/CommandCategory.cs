namespace HambotV2.Commands
{
    /// <summary>
    /// Help-list grouping only: the declaration order is the groups' display order, and a category never affects permissions, cooldowns, or execution.
    /// </summary>
    internal enum CommandCategory
    {
        General,
        Quotes,
        CustomResponses,
        Reminders,
        PermissionsAndSettings,
        Moderation,
        BackupsAndStability,
        BotProfile,
        Llm
    }

    internal static class CommandCategories
    {
        public const CommandCategory Minimum = CommandCategory.General;
        public const CommandCategory Maximum = CommandCategory.Llm;

        public static bool IsValid(CommandCategory category) => category >= Minimum && category <= Maximum;

        public static string Header(CommandCategory category) => category switch
        {
            CommandCategory.General => "General",
            CommandCategory.Quotes => "Quotes",
            CommandCategory.CustomResponses => "Custom responses",
            CommandCategory.Reminders => "Reminders",
            CommandCategory.PermissionsAndSettings => "Permissions & settings",
            CommandCategory.Moderation => "Moderation",
            CommandCategory.BackupsAndStability => "Backups & stability",
            CommandCategory.BotProfile => "Bot profile",
            CommandCategory.Llm => "LLM",
            _ => "Unknown"
        };
    }
}
