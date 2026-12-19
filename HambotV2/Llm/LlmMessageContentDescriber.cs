using System.Text;

using Discord;

namespace HambotV2.Llm
{
    /// <summary>Describes a message's text content plus its attachments as plain text for LLM prompts (FR-239),
    /// shared by every LLM surface so attachment handling is never reimplemented per feature.
    /// Attachment content is never downloaded or read.</summary>
    internal static class LlmMessageContentDescriber
    {
        public static string Describe(IMessage message)
        {
            var builder = new StringBuilder(message.Content);

            foreach (var attachment in message.Attachments)
            {
                string description = $"[attachment: {attachment.Filename} ({attachment.ContentType ?? "unknown type"}, {attachment.Size} bytes)]";
                // Images are described inline; other files note their presence for the model to ask about.
                if (attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
                    description = $"[image: {attachment.Filename}]";
                builder.AppendLine(description);
            }

            return builder.ToString().Trim();
        }
    }
}
