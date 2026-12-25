using System.Windows.Input;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;
using Inferno.Shared;

namespace Inferno.Client.Models;

public sealed class SearchResultViewModel
{
    public SearchResultViewModel(MessageDto message)
    {
        Id = message.Id;
        ChannelId = message.ChannelId;
        AuthorName = message.AuthorName;
        AuthorAccent = message.AuthorAccent;
        IsEncrypted = MessageEncryption.IsClaimed(message.EncryptedContent);
        Content = DisplayContent(message.Content, message.Attachments is { Count: > 0 }, IsEncrypted, string.Empty);
        SentAt = message.SentAt;
        IsWhisper = false;
    }

    /// <summary>A hit of the search on this device: opened and checked here.</summary>
    /// <param name="channelId">The private room, or empty for a whisper.</param>
    /// <param name="whisperConversationId">The whisper, or null for a room.</param>
    public SearchResultViewModel(
        Inferno.Client.Services.ConversationSearch.Entry entry,
        Guid channelId,
        Guid? whisperConversationId)
    {
        Id = entry.MessageId;
        ChannelId = channelId;
        ConversationId = whisperConversationId ?? Guid.Empty;
        IsWhisper = whisperConversationId is not null;
        AuthorName = entry.AuthorName;
        AuthorAccent = entry.AuthorAccent;
        IsEncrypted = true;
        Content = !string.IsNullOrWhiteSpace(entry.Text)
            ? entry.Text
            : entry.FileNames.Count > 0
                ? AppLocalization.Format("Datei: {0}", entry.FileNames[0])
                : string.Empty;
        SentAt = entry.SentAt;
    }

    /// <summary>
    /// The text shown for a hit. Hits are not decrypted, so a message that
    /// claims to be encrypted never shows the server's text: next to the
    /// E2EE badge that text would look verified.
    /// </summary>
    private static string DisplayContent(string content, bool hasAttachments, bool encrypted, string empty)
    {
        if (encrypted)
        {
            return AppLocalization.Translate("Verschlüsselte Nachricht");
        }

        return string.IsNullOrWhiteSpace(content)
            ? hasAttachments ? AppLocalization.Translate("Datei geteilt") : empty
            : content;
    }

    public Guid Id { get; }
    public Guid ChannelId { get; }
    public Guid ConversationId { get; }
    public ICommand? OpenCommand { get; set; }
    public string AuthorName { get; }
    public string AuthorAccent { get; }
    public string Content { get; }
    public DateTimeOffset SentAt { get; }
    public bool IsWhisper { get; }
    public bool IsEncrypted { get; }
    public string TimeLabel => SentAt.ToLocalTime().ToString("dd.MM.yyyy · HH:mm");
    public bool IsAdminAuthor => false;
}
