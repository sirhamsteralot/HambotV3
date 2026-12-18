using Microsoft.EntityFrameworkCore;

namespace HambotV2.Connections
{
    /// <summary>
    /// Persistence abstraction used by the command pipeline. It exposes only the
    /// members commands and permission checks need, so they can be unit-tested against any
    /// implementation — e.g. the EF InMemory provider — without a reachable database.
    /// </summary>
    internal interface IDatabaseContext : IDisposable
    {
        DbSet<DatabaseContext.User> Users { get; }

        DbSet<DatabaseContext.CommandMetaData> Commands { get; }

        DbSet<DatabaseContext.GuildSetting> GuildSettings { get; }

        DbSet<DatabaseContext.Quote> Quotes { get; }

        DbSet<DatabaseContext.CustomResponse> CustomResponses { get; }

        DbSet<DatabaseContext.Reminder> Reminders { get; }

        DbSet<DatabaseContext.BotSetting> BotSettings { get; }

        DbSet<DatabaseContext.BotBan> BotBans { get; }

        DbSet<DatabaseContext.GuildLlmChannel> GuildLlmChannels { get; }

        DbSet<DatabaseContext.GuildLlmKeyword> GuildLlmKeywords { get; }

        DbSet<DatabaseContext.GuildLlmChatSetting> GuildLlmChatSettings { get; }

        DbSet<DatabaseContext.LinkFixMapping> LinkFixMappings { get; }

        DbSet<DatabaseContext.TrackedReactionEmoji> TrackedReactionEmojis { get; }

        DbSet<DatabaseContext.TrackedReactionEmojiAlias> TrackedReactionEmojiAliases { get; }

        DbSet<DatabaseContext.ExcludedReactionMessage> ExcludedReactionMessages { get; }

        DbSet<DatabaseContext.ReactionScore> ReactionScores { get; }

        DbSet<DatabaseContext.ReactionHighscore> ReactionHighscores { get; }

        DbSet<DatabaseContext.AssistAllowedUser> AssistAllowedUsers { get; }

        DbSet<DatabaseContext.AssistUserSetting> AssistUserSettings { get; }

        DbSet<DatabaseContext.AssistMessage> AssistMessages { get; }

        DbSet<DatabaseContext.AssistMemory> AssistMemories { get; }

        DbSet<DatabaseContext.AssistWatchTask> AssistWatchTasks { get; }

        DbSet<DatabaseContext.AssistConnector> AssistConnectors { get; }

        Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
    }
}
