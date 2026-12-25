using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Inferno.Client.Localization;
using Inferno.Client.Services;

namespace Inferno.Client.Android;

/// <summary>
/// Runs while the app is in a voice call. From Android 11 on, an app in the
/// background gets only silence from the microphone unless a foreground
/// service of type "microphone" runs: switching to another app or turning the
/// screen off kept the call connected, but nobody heard the user any more.
/// The ongoing notification offers mute and leave.
/// </summary>
/// <remarks>
/// Started by <see cref="VoiceCallNotification"/> while the app is in the
/// foreground (Android only allows a microphone service to start then) and
/// updated through the notification manager afterwards, which needs no start
/// from the background.
/// </remarks>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMicrophone)]
public sealed class VoiceForegroundService : Service
{
    internal const string ChannelId = "inferno_voice_call";
    internal const int NotificationId = 4702;
    internal const string ExtraRoom = "inferno.voice.room";
    internal const string ExtraMuted = "inferno.voice.muted";

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var room = intent?.GetStringExtra(ExtraRoom) ?? string.Empty;
        var muted = intent?.GetBooleanExtra(ExtraMuted, false) ?? false;
        try
        {
            var notification = BuildNotification(this, room, muted);
            // The microphone type exists from Android 11 on, which is also
            // when background microphone access started to need it; Android
            // 10 does not know the flag.
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                StartForeground(NotificationId, notification, ForegroundService.TypeMicrophone);
            }
            else
            {
                StartForeground(NotificationId, notification);
            }
        }
        catch (Exception exception)
        {
            // No microphone permission, or started while the app was not in
            // the foreground: the call goes on, but only while it is.
            ClientLog.Warning(exception, "Could not keep the voice call in the foreground.");
            StopSelf();
        }

        // Not restarted by the system: a call needs the app's session.
        return StartCommandResult.NotSticky;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        // Swiped away from the recent apps: the call ends with the app.
        VoiceCallActionReceiver.LeaveRequested?.Invoke();
        StopSelf();
        base.OnTaskRemoved(rootIntent);
    }

    internal static void Start(Context context, string room, bool muted)
    {
        var intent = new Intent(context, typeof(VoiceForegroundService));
        intent.PutExtra(ExtraRoom, room);
        intent.PutExtra(ExtraMuted, muted);
        ContextCompat.StartForegroundService(context, intent);
    }

    internal static void Update(Context context, string room, bool muted)
    {
        EnsureChannel(context);
        NotificationManagerCompat.From(context)?.Notify(NotificationId, BuildNotification(context, room, muted));
    }

    internal static void Stop(Context context) =>
        context.StopService(new Intent(context, typeof(VoiceForegroundService)));

    private static Notification BuildNotification(Context context, string room, bool muted)
    {
        EnsureChannel(context);
        var open = new Intent(context, typeof(MainActivity));
        open.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var openPending = PendingIntent.GetActivity(
            context,
            NotificationId,
            open,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

#pragma warning disable CS8602 // Android Java bindings lose fluent builder nullability.
        var builder = new NotificationCompat.Builder(context, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_notification)
            .SetContentTitle(string.IsNullOrWhiteSpace(room)
                ? AppLocalization.Translate("Im Voice-Raum")
                : AppLocalization.Format("Im Voice-Raum {0}", room))
            .SetContentText(muted
                ? AppLocalization.Translate("Mikrofon stumm")
                : AppLocalization.Translate("Mikrofon an"))
            .SetContentIntent(openPending)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetCategory(NotificationCompat.CategoryCall)
            .AddAction(0, muted ? AppLocalization.Translate("Stumm aus") : AppLocalization.Translate("Stumm"), ActionIntent(context, VoiceCallActionReceiver.ActionToggleMute))
            .AddAction(0, AppLocalization.Translate("Verlassen"), ActionIntent(context, VoiceCallActionReceiver.ActionLeave));
        return builder.Build()!;
#pragma warning restore CS8602
    }

    private static PendingIntent? ActionIntent(Context context, string action)
    {
        var intent = new Intent(context, typeof(VoiceCallActionReceiver));
        intent.SetAction(action);
        return PendingIntent.GetBroadcast(
            context,
            action.GetHashCode(StringComparison.Ordinal),
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

    private static void EnsureChannel(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) ||
            context.GetSystemService(NotificationService) is not NotificationManager manager)
        {
            return;
        }

        var channel = new NotificationChannel(
            ChannelId,
            AppLocalization.Translate("Inferno-Voice"),
            NotificationImportance.Low);
        channel.SetSound(null, null);
        manager.CreateNotificationChannel(channel);
    }
}

/// <summary>The mute and leave buttons of the voice call notification.</summary>
[BroadcastReceiver(Exported = false)]
public sealed class VoiceCallActionReceiver : BroadcastReceiver
{
    public const string ActionToggleMute = "net.inferno.messenger.VOICE_TOGGLE_MUTE";
    public const string ActionLeave = "net.inferno.messenger.VOICE_LEAVE";

    /// <summary>Set by <see cref="VoiceCallNotification"/> for the running shell.</summary>
    public static System.Action? MuteToggleRequested { get; set; }

    public static System.Action? LeaveRequested { get; set; }

    public override void OnReceive(Context? context, Intent? intent)
    {
        switch (intent?.Action)
        {
            case ActionToggleMute:
                MuteToggleRequested?.Invoke();
                break;
            case ActionLeave:
                LeaveRequested?.Invoke();
                break;
        }
    }
}
