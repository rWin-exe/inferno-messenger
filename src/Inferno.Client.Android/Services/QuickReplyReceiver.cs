using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

/// <summary>
/// Receives the RemoteInput reply from the Android notification and sends it
/// through the authenticated HTTP quick-reply endpoint. It runs even when the
/// Avalonia activity is not currently visible.
/// </summary>
[BroadcastReceiver(Exported = false)]
public sealed class QuickReplyReceiver : BroadcastReceiver
{
    public const string Action = "net.inferno.messenger.QUICK_REPLY";
    public const string ReplyKey = "inferno.reply";
    public const string ExtraTarget = "inferno.target";
    public const string ExtraMessageId = "inferno.message_id";
    public const string ExtraIsWhisper = "inferno.is_whisper";
    public const string ExtraIsPrivate = "inferno.is_private";
    public const string ExtraPeerUserId = "inferno.peer_user_id";
    public const string ExtraNotificationId = "inferno.notification_id";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
        {
            return;
        }

        var text = AndroidX.Core.App.RemoteInput.GetResultsFromIntent(intent)?
            .GetCharSequence(ReplyKey)?
            .ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                await QuickReplyRuntime.SendAsync(context, intent, text);
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "Android quick reply failed.");
                await QuickReplyRuntime.ShowErrorAsync(context, ErrorMessages.For(exception));
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}

internal static class QuickReplyRuntime
{
    public static async Task SendAsync(Context context, Intent intent, string text)
    {
        var reply = new NotificationReplyContext(
            intent.GetStringExtra(QuickReplyReceiver.ExtraTarget) ?? string.Empty,
            Guid.TryParse(intent.GetStringExtra(QuickReplyReceiver.ExtraMessageId), out var messageId) ? messageId : Guid.Empty,
            intent.GetBooleanExtra(QuickReplyReceiver.ExtraIsWhisper, false),
            Guid.TryParse(intent.GetStringExtra(QuickReplyReceiver.ExtraPeerUserId), out var peerUserId) ? peerUserId : null,
            intent.GetBooleanExtra(QuickReplyReceiver.ExtraIsPrivate, false));
        await QuickReplySender.SendAsync(reply, text);

        var notificationId = intent.GetIntExtra(QuickReplyReceiver.ExtraNotificationId, 0);
        if (notificationId != 0)
        {
            NotificationManagerCompat.From(context)?.Cancel(notificationId);
        }
    }

    public static async Task ShowErrorAsync(Context context, string message)
    {
        try
        {
            var notifications = new DesktopNotificationService();
            await notifications.ShowAsync(
                AppLocalization.Translate("Antwort konnte nicht gesendet werden"),
                message,
                $"quick-reply-error:{Guid.NewGuid():D}");
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not display the Android quick-reply error.");
        }
    }
}
