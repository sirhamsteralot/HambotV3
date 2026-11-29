using HambotV2.Connections;
using HambotV2.ReactionHighscores;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// Registers the reaction-highscore commands: the on-demand board (tier 0, text-only) and the admin
    /// commands (tier 2, slash-eligible). The optional dependencies flow through from DI; null keeps the
    /// registry usable in tests (the affected commands then report "not configured" at execution time).
    /// </summary>
    internal static class RegisterReactionHighscoreCommands
    {
        public static void RegisterCommands(
            ICommandService commandService,
            ReactionHighscoresSettings? settings = null,
            ReactionHighscoreService? service = null,
            IGuildChannelLookup? channelLookup = null)
        {
            commandService.RegisterCommand("reactionhighscores", new ReactionHighscoresCommand(service, settings));
            commandService.RegisterCommand("reactiontrack", new ReactionTrackCommand(settings, service));
            commandService.RegisterCommand("reactionuntrack", new ReactionUntrackCommand(service));
            commandService.RegisterCommand("reactiontracklist", new ReactionTrackListCommand(settings));
            commandService.RegisterCommand("reactiontrackclear", new ReactionTrackClearCommand(service));
            commandService.RegisterCommand("reactionhighscoreignore", new ReactionHighscoreIgnoreCommand(settings, service));
            commandService.RegisterCommand("reactionhighscorechannel", new ReactionHighscoreChannelCommand(channelLookup));
            commandService.RegisterCommand("reactionhighscoreboard", new ReactionHighscoreBoardCommand(channelLookup, service));
        }
    }
}
