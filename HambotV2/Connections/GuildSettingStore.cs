namespace HambotV2.Connections
{
    /// <summary>Single upsert path for a guild's <see cref="DatabaseContext.GuildSetting"/> row: a key lookup (<c>FindAsync</c>) — which also sees an already-tracked unsaved row, unlike a query — adding a fresh row when none exists; the caller saves afterwards.</summary>
    internal static class GuildSettingStore
    {
        public static async Task<DatabaseContext.GuildSetting> GetOrAddAsync(IDatabaseContext database, ulong guildId)
        {
            var setting = await database.GuildSettings.FindAsync(guildId);
            if (setting is not null)
                return setting;

            setting = new DatabaseContext.GuildSetting { GuildId = guildId };
            database.GuildSettings.Add(setting);
            return setting;
        }
    }
}
