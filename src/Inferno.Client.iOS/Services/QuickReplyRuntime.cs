using Foundation;
using Inferno.Client.Localization;
using UserNotifications;

namespace Inferno.Client.Services;

/// <summary>
/// Sends a reply from an iOS notification action through
/// <see cref="QuickReplySender"/>, as on Android, and says so in a
/// notification when it could not be sent.
/// </summary>
internal static class QuickReplyRuntime
{
    public static async Task SendAsync(NotificationReplyContext context, string text)
    {
        try
        {
            await QuickReplySender.SendAsync(context, text);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "iOS notification quick reply failed.");
            await ShowErrorAsync(ErrorMessages.For(exception));
        }
    }

    private static Task ShowErrorAsync(string message)
    {
        var content = new UNMutableNotificationContent
        {
            Title = AppLocalization.Translate("Antwort konnte nicht gesendet werden"),
            Body = message,
            Sound = UNNotificationSound.Default
        };
        var request = UNNotificationRequest.FromIdentifier(
            Guid.NewGuid().ToString("N"),
            content,
            null);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        UNUserNotificationCenter.Current.AddNotificationRequest(request, error =>
        {
            if (error is not null)
            {
                ClientLog.Warning("Could not display the iOS quick-reply error: {Error}", error.LocalizedDescription);
            }

            completion.TrySetResult(error is null);
        });
        return completion.Task;
    }
}
