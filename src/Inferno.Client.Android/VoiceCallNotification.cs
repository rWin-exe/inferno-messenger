using System.ComponentModel;
using Avalonia.Threading;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Android;

/// <summary>
/// Starts <see cref="VoiceForegroundService"/> when the shell joins a voice
/// room, keeps its notification in step with mute, and stops it when the
/// call ends (or the account signs out). Its buttons act through the shell's
/// own commands, so the server and the interface see the same as a tap in
/// the app.
/// </summary>
internal static class VoiceCallNotification
{
    private static ShellViewModel? s_shell;
    private static bool s_running;
    private static (string Room, bool Muted) s_shown;

    public static void Attach(ShellViewModel shell)
    {
        Detach();
        s_shell = shell;
        shell.PropertyChanged += OnShellChanged;
        shell.SignedOut += Detach;
        VoiceCallActionReceiver.MuteToggleRequested = () => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(s_shell, shell) && shell.ToggleMuteCommand.CanExecute(null))
            {
                shell.ToggleMuteCommand.Execute(null);
            }
        });
        VoiceCallActionReceiver.LeaveRequested = () => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(s_shell, shell) && shell.DisconnectVoiceCommand.CanExecute(null))
            {
                shell.DisconnectVoiceCommand.Execute(null);
            }
        });
        Update();
    }

    private static void Detach()
    {
        if (s_shell is { } shell)
        {
            shell.PropertyChanged -= OnShellChanged;
            shell.SignedOut -= Detach;
        }

        s_shell = null;
        VoiceCallActionReceiver.MuteToggleRequested = null;
        VoiceCallActionReceiver.LeaveRequested = null;
        StopService();
    }

    private static void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.IsVoiceConnected)
            or nameof(ShellViewModel.IsVoiceConnecting)
            or nameof(ShellViewModel.IsVoiceReconnecting)
            or nameof(ShellViewModel.IsMuted)
            or nameof(ShellViewModel.ActiveVoiceRoomName))
        {
            Update();
        }
    }

    private static void Update()
    {
        if (s_shell is not { } shell)
        {
            StopService();
            return;
        }

        // Also while connecting and reconnecting: the microphone opens during
        // the join, and a reconnect has to work with the screen off.
        var inCall = shell.IsVoiceConnected || shell.IsVoiceConnecting || shell.IsVoiceReconnecting;
        if (!inCall)
        {
            StopService();
            return;
        }

        var context = global::Android.App.Application.Context;
        var state = (shell.ActiveVoiceRoomName ?? string.Empty, shell.IsMuted);
        try
        {
            if (!s_running)
            {
                VoiceForegroundService.Start(context, state.Item1, state.IsMuted);
                s_running = true;
            }
            else if (state != s_shown)
            {
                VoiceForegroundService.Update(context, state.Item1, state.IsMuted);
            }

            s_shown = state;
        }
        catch (Exception exception)
        {
            // E.g. not allowed from the background (Android 12+): the call
            // keeps working while the app is in front.
            ClientLog.Warning(exception, "Could not start the voice call service.");
        }
    }

    private static void StopService()
    {
        if (!s_running)
        {
            return;
        }

        s_running = false;
        s_shown = default;
        try
        {
            VoiceForegroundService.Stop(global::Android.App.Application.Context);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not stop the voice call service.");
        }
    }
}
