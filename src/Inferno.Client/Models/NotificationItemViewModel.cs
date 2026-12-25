using System.Windows.Input;

namespace Inferno.Client.Models;

public sealed class NotificationItemViewModel
{
    public NotificationItemViewModel(
        string title,
        string body,
        string timeLabel,
        string target,
        ICommand openCommand,
        ICommand? replyCommand = null,
        Guid messageId = default,
        string? accent = null)
    {
        Title = title;
        Body = body;
        TimeLabel = timeLabel;
        Target = target;
        OpenCommand = openCommand;
        ReplyCommand = replyCommand;
        MessageId = messageId;
        Accent = string.IsNullOrWhiteSpace(accent) ? "#F2A65A" : accent;

        var separator = title.LastIndexOf(" · ", StringComparison.Ordinal);
        Conversation = separator > 0 ? title[..separator] : string.Empty;
        Sender = separator > 0 ? title[(separator + 3)..] : title;
        Initials = BuildInitials(Sender);
    }

    public string Title { get; }
    public string Conversation { get; }
    public string Sender { get; }
    public string Initials { get; }
    public string Body { get; }
    public string TimeLabel { get; }
    public string Target { get; }
    public ICommand OpenCommand { get; }
    public ICommand? ReplyCommand { get; }
    public Guid MessageId { get; }
    public string Accent { get; }
    public bool CanReply => ReplyCommand is not null;

    private static string BuildInitials(string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return "?";
        }

        if (parts.Length == 1)
        {
            return parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant();
        }

        return string.Concat(parts[0][0], parts[^1][0]).ToUpperInvariant();
    }
}
