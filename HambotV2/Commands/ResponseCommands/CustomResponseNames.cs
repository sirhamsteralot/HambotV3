using System.Text.RegularExpressions;

namespace HambotV2.Commands.ResponseCommands
{
    /// <summary>The single validation point, so every write path validates names identically.</summary>
    internal static class CustomResponseNames
    {
        public const int MaxLength = 32;

        private static readonly Regex ValidName = new("^[a-z0-9_-]{1,32}$", RegexOptions.Compiled);

        public static bool IsValid(string name) => ValidName.IsMatch(name);
    }
}
