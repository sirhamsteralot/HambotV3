using System.Text;
using System.Text.Json;
using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// Full data export (FR-248): <c>!dotexport</c> dumps the invoker's DotMessage and DotMemory
    /// rows as JSON. Tier 0, DM-usable.
    /// </summary>
    internal sealed class DotExportCommand : ICommand
    {
        public string Name => "dotexport";
        public string Description => "Exports all your dot data (messages, memories) as JSON";
        public string Usage => "dotexport";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;

            var messages = await context.DbContext.DotMessages
                .Where(row => row.DiscordId == userId)
                .OrderBy(row => row.TimestampUtc)
                .Select(row => new { row.TimestampUtc, row.Role, row.Content })
                .ToListAsync();

            var memories = await context.DbContext.DotMemories
                .Where(row => row.DiscordId == userId)
                .OrderBy(row => row.Key)
                .Select(row => new { row.Key, row.Value, row.UpdatedAtUtc })
                .ToListAsync();

            var setting = await context.DbContext.DotUserSettings.FindAsync([userId]);

            var export = new
            {
                ExportedAtUtc = DateTimeOffset.UtcNow,
                Settings = setting is null ? null : new
                {
                    setting.Enabled,
                    setting.ReadOnly,
                    setting.DailyDigestEnabled,
                    setting.DailyDigestHourUtc,
                    Persona = setting.Persona is null ? null : "(set)"
                },
                Memories = memories,
                Messages = messages
            };

            string json = JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = true });

            // Discord messages cap at 2000 chars; send as a file attachment.
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            await message.Channel.SendFileAsync(stream, $"dot-export-{userId}.json", "Your dot data export.");
        }
    }
}
