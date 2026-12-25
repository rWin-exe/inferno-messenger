using Android.App;
using Android.Content;
using Android.Media;
using Android.OS;
using AndroidX.Core.App;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

public sealed class DesktopNotificationService
{
    private const string ChannelId = "inferno_messages_v2";
    private static bool _channelCreated;
    private static readonly Lock ChannelGate = new();

    public bool IsSupported => true;
    public string SupportText => AppLocalization.Translate("Android-Benachrichtigungen sind verfügbar.");

    private static readonly Lock TargetGate = new();
    private static Action<string>? s_activated;
    private static string? s_pendingTarget;

    /// <summary>
    /// A tapped notification's conversation ("room:…", "whisper:…"). A tap
    /// that started the app arrives before the shell listens; it is kept and
    /// handed to the first listener.
    /// </summary>
    public event Action<string>? ActionActivated
    {
        add
        {
            string? pending;
            lock (TargetGate)
            {
                s_activated += value;
                pending = s_pendingTarget;
                s_pendingTarget = null;
            }

            if (pending is not null)
            {
                value?.Invoke(pending);
            }
        }
        remove
        {
            lock (TargetGate)
            {
                s_activated -= value;
            }
        }
    }

    /// <summary>Called by the activity for an intent from a notification.</summary>
    public static void Activate(string target)
    {
        Action<string>? handlers;
        lock (TargetGate)
        {
            handlers = s_activated;
            if (handlers is null)
            {
                s_pendingTarget = target;
                return;
            }
        }

        handlers(target);
    }

    public async Task PlayNotificationSoundAsync()
    {
        try
        {
            using var tone = new ToneGenerator(global::Android.Media.Stream.Notification, 55);
            tone.StartTone(global::Android.Media.Tone.PropBeep2, 180);
            await Task.Delay(260);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not play the notification sound.");
        }
    }

    public async Task PlayMessageSoundAsync()
    {
        try
        {
            using var tone = new ToneGenerator(global::Android.Media.Stream.Notification, 30);
            tone.StartTone(global::Android.Media.Tone.PropBeep, 130);
            await Task.Delay(220);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not play the foreground message sound.");
        }
    }

    public Task<bool> ShowAsync(
        string title,
        string body,
        string? actionTarget = null,
        NotificationReplyContext? replyContext = null)
    {
        try
        {
            var context = global::Android.App.Application.Context;
            if (context is null)
            {
                return Task.FromResult(false);
            }

            var manager = NotificationManagerCompat.From(context);
            EnsureChannel(context);
            if (manager is null)
            {
                return Task.FromResult(false);
            }

            var intent = new Intent(context, typeof(global::Inferno.Client.Android.MainActivity));
            intent.SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            if (!string.IsNullOrWhiteSpace(actionTarget))
            {
                intent.PutExtra("inferno.target", actionTarget);
            }

            var requestCode = actionTarget?.GetHashCode(StringComparison.Ordinal) ?? 0;
            var pending = PendingIntent.GetActivity(
                context,
                requestCode,
                intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            var notificationId = Math.Abs(actionTarget?.GetHashCode(StringComparison.Ordinal) ?? 1);

            var sound = RingtoneManager.GetDefaultUri(RingtoneType.Notification);
            var parts = title.Split(" · ", StringSplitOptions.None);
            var sender = parts.Length > 1 ? parts[^1] : title;
            var conversation = parts.Length > 1 ? string.Join(" · ", parts[..^1]) : "Inferno";
#pragma warning disable CS8602 // Java builder APIs are annotated as nullable in the binding.
            var person = new AndroidX.Core.App.Person.Builder().SetName(sender).Build()!;
            var style = new NotificationCompat.MessagingStyle(person)
                .SetConversationTitle(conversation)
                .AddMessage(body, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), person);
            var builder = new NotificationCompat.Builder(context!, ChannelId)!;
            if (replyContext is not null)
            {
                var replyIntent = new Intent(context, typeof(global::Inferno.Client.Services.QuickReplyReceiver));
                replyIntent.SetAction(global::Inferno.Client.Services.QuickReplyReceiver.Action);
                replyIntent.PutExtra(global::Inferno.Client.Services.QuickReplyReceiver.ExtraTarget, replyContext.Target);
                replyIntent.PutExtra(global::Inferno.Client.Services.QuickReplyReceiver.ExtraMessageId, replyContext.MessageId.ToString("D"));
                replyIntent.PutExtra(global::Inferno.Client.Services.QuickReplyReceiver.ExtraIsWhisper, replyContext.IsWhisper);
                replyIntent.PutExtra(global::Inferno.Client.Services.QuickReplyReceiver.ExtraIsPrivate, replyContext.IsPrivate);
                replyIntent.PutExtra(global::Inferno.Client.Services.QuickReplyReceiver.ExtraNotificationId, notificationId);
                if (replyContext.PeerUserId is { } peerUserId)
                {
                    replyIntent.PutExtra(global::Inferno.Client.Services.QuickReplyReceiver.ExtraPeerUserId, peerUserId.ToString("D"));
                }

                var replyFlags = PendingIntentFlags.UpdateCurrent;
                if (OperatingSystem.IsAndroidVersionAtLeast(31))
                {
                    replyFlags |= PendingIntentFlags.Mutable;
                }

                var replyPending = PendingIntent.GetBroadcast(
                    context,
                    requestCode + 1000,
                    replyIntent,
                    replyFlags);
                var remoteInput = new AndroidX.Core.App.RemoteInput.Builder(global::Inferno.Client.Services.QuickReplyReceiver.ReplyKey)
                    .SetLabel(AppLocalization.Translate("Antworten"))
                    .Build();
                var replyAction = new NotificationCompat.Action.Builder(
                    global::Inferno.Client.Android.Resource.Drawable.ic_notification,
                    AppLocalization.Translate("Antworten"),
                    replyPending)
                    .AddRemoteInput(remoteInput)
                    .SetAllowGeneratedReplies(true)
                    .Build();
                builder.AddAction(replyAction);
            }

            var notification = builder
                .SetSmallIcon(global::Inferno.Client.Android.Resource.Drawable.ic_notification)
                .SetContentTitle(title)
                .SetContentText(body)
                .SetStyle(style)
                .SetContentIntent(pending)
                .SetAutoCancel(true)
                .SetPriority(NotificationCompat.PriorityHigh)
                .SetCategory(NotificationCompat.CategoryMessage)
                .SetSound(sound!)
                .SetDefaults((int)NotificationDefaults.Sound)
                .Build();
#pragma warning restore CS8602

            manager.Notify(notificationId, notification);
            return Task.FromResult(true);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not show an Android notification.");
            return Task.FromResult(false);
        }
    }

    private static void EnsureChannel(Context context)
    {
        if (_channelCreated || !OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }

        lock (ChannelGate)
        {
            if (_channelCreated)
            {
                return;
            }

            var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
            if (manager is null)
            {
                return;
            }

            var sound = RingtoneManager.GetDefaultUri(RingtoneType.Notification);
#pragma warning disable CS8602 // Java builder APIs are annotated as nullable in the binding.
            var attributes = new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.Notification)
                .SetContentType(AudioContentType.Sonification)
                .Build()!;
            var channel = new NotificationChannel(
                ChannelId,
                AppLocalization.Translate("Inferno-Nachrichten"),
                NotificationImportance.High)
            {
                Description = AppLocalization.Translate("Neue Raum- und Flüsternachrichten")
            };
            channel.SetSound(sound!, attributes);
            channel.EnableVibration(true);
#pragma warning restore CS8602
            manager.CreateNotificationChannel(channel);
            _channelCreated = true;
        }
    }
}
