using AudioToolbox;
using Foundation;
using Inferno.Client.Localization;
using UserNotifications;

namespace Inferno.Client.Services;

/// <summary>
/// Native iOS local notifications with text-input quick reply. Local
/// notifications are enough for the current client because message delivery is
/// handled by the realtime connection; no APNs provider is required.
/// </summary>
public sealed class DesktopNotificationService
{
    private const string ReplyCategory = "inferno.reply";
    private const string TargetKey = "inferno.target";
    private const string MessageIdKey = "inferno.message_id";
    private const string WhisperKey = "inferno.is_whisper";
    private const string PeerIdKey = "inferno.peer_user_id";
    private const string PrivateKey = "inferno.is_private";
    private const string DismissAction = "com.apple.UNNotificationDismissActionIdentifier";

    private readonly NotificationCenterDelegate _delegate;
    private readonly SystemSound _sound = new(1007);
    private bool _authorizationRequested;

    public DesktopNotificationService()
    {
        _delegate = new NotificationCenterDelegate(this);
        var center = UNUserNotificationCenter.Current;
        center.Delegate = _delegate;

        var reply = UNTextInputNotificationAction.FromIdentifier(
            "reply",
            AppLocalization.Translate("Antworten"),
            UNNotificationActionOptions.None,
            AppLocalization.Translate("Senden"),
            AppLocalization.Translate("Nachricht"));
        var open = UNNotificationAction.FromIdentifier(
            "open",
            AppLocalization.Translate("Öffnen"),
            UNNotificationActionOptions.Foreground);
        var category = UNNotificationCategory.FromIdentifier(
            ReplyCategory,
            [reply, open],
            [],
            UNNotificationCategoryOptions.None);
        center.SetNotificationCategories(new NSSet<UNNotificationCategory>(new UNNotificationCategory[] { category }));
    }

    public bool IsSupported => true;

    public string SupportText => AppLocalization.Translate("iOS-Benachrichtigungen sind verfügbar.");

    public event Action<string>? ActionActivated;

    public Task PlayNotificationSoundAsync()
    {
        _sound.PlaySystemSound();
        return Task.CompletedTask;
    }

    public Task PlayMessageSoundAsync()
    {
        _sound.PlaySystemSound();
        return Task.CompletedTask;
    }

    public Task<bool> ShowAsync(
        string title,
        string body,
        string? actionTarget = null,
        NotificationReplyContext? replyContext = null)
    {
        title = title.Trim();
        body = body.Trim();
        if (title.Length == 0 || body.Length == 0)
        {
            return Task.FromResult(false);
        }

        EnsureAuthorization();

        var content = new UNMutableNotificationContent
        {
            Title = title,
            Body = body,
            Sound = UNNotificationSound.Default
        };

        if (replyContext is not null)
        {
            content.CategoryIdentifier = ReplyCategory;
            content.UserInfo = BuildUserInfo(replyContext);
        }
        else if (!string.IsNullOrWhiteSpace(actionTarget))
        {
            content.UserInfo = BuildUserInfo(new NotificationReplyContext(
                actionTarget,
                Guid.Empty,
                false,
                null,
                false));
        }

        var request = UNNotificationRequest.FromIdentifier(
            Guid.NewGuid().ToString("N"),
            content,
            null);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        UNUserNotificationCenter.Current.AddNotificationRequest(request, error =>
        {
            if (error is not null)
            {
                ClientLog.Warning("Could not display the iOS notification: {Error}", error.LocalizedDescription);
                completion.TrySetResult(false);
            }
            else
            {
                completion.TrySetResult(true);
            }
        });
        return completion.Task;
    }

    public void EnsureAuthorization()
    {
        if (_authorizationRequested)
        {
            return;
        }

        _authorizationRequested = true;
        UNUserNotificationCenter.Current.RequestAuthorization(
            UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound | UNAuthorizationOptions.Badge,
            (granted, error) =>
            {
                if (error is not null)
                {
                    ClientLog.Warning("Could not request iOS notification permission: {Error}", error.LocalizedDescription);
                }
                else if (!granted)
                {
                    ClientLog.Warning("The user denied iOS notification permission.");
                }
            });
    }

    private static NSDictionary BuildUserInfo(NotificationReplyContext context)
    {
        var info = new NSMutableDictionary<NSString, NSObject>();
        info[new NSString(TargetKey)] = new NSString(context.Target);
        info[new NSString(MessageIdKey)] = new NSString(context.MessageId.ToString("D"));
        info[new NSString(WhisperKey)] = new NSString(context.IsWhisper.ToString());
        info[new NSString(PeerIdKey)] = new NSString(context.PeerUserId?.ToString("D") ?? string.Empty);
        info[new NSString(PrivateKey)] = new NSString(context.IsPrivate.ToString());
        return info;
    }

    private static NotificationReplyContext? ReadContext(UNNotificationResponse response)
    {
        var info = response.Notification.Request.Content.UserInfo;
        var target = info.ObjectForKey(new NSString(TargetKey))?.ToString();
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var messageId = Guid.TryParse(
            info.ObjectForKey(new NSString(MessageIdKey))?.ToString(),
            out var parsedMessageId)
            ? parsedMessageId
            : Guid.Empty;
        var isWhisper = bool.TryParse(
            info.ObjectForKey(new NSString(WhisperKey))?.ToString(),
            out var parsedWhisper) && parsedWhisper;
        var isPrivate = bool.TryParse(
            info.ObjectForKey(new NSString(PrivateKey))?.ToString(),
            out var parsedPrivate) && parsedPrivate;
        var peerId = Guid.TryParse(
            info.ObjectForKey(new NSString(PeerIdKey))?.ToString(),
            out var parsedPeerId)
            ? parsedPeerId
            : (Guid?)null;

        return new NotificationReplyContext(target, messageId, isWhisper, peerId, isPrivate);
    }

    private sealed class NotificationCenterDelegate(DesktopNotificationService owner)
        : UNUserNotificationCenterDelegate
    {
        public override void WillPresentNotification(
            UNUserNotificationCenter center,
            UNNotification notification,
            Action<UNNotificationPresentationOptions> completionHandler) =>
            completionHandler(UNNotificationPresentationOptions.Banner |
                              UNNotificationPresentationOptions.Sound);

        public override void DidReceiveNotificationResponse(
            UNUserNotificationCenter center,
            UNNotificationResponse response,
            Action completionHandler)
        {
            try
            {
                var context = ReadContext(response);
                if (response is UNTextInputNotificationResponse textResponse &&
                    context is not null &&
                    !string.IsNullOrWhiteSpace(textResponse.UserText))
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await QuickReplyRuntime.SendAsync(context, textResponse.UserText);
                            center.RemoveDeliveredNotifications([response.Notification.Request.Identifier]);
                        }
                        finally
                        {
                            completionHandler();
                        }
                    });
                    return;
                }

                if (response.ActionIdentifier != DismissAction &&
                    context is not null)
                {
                    owner.ActionActivated?.Invoke(context.Target);
                }
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "Could not process the iOS notification response.");
            }

            completionHandler();
        }
    }
}
