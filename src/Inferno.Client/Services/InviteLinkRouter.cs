using Avalonia.Controls.ApplicationLifetimes;

namespace Inferno.Client.Services;

/// <summary>
/// Takes the <c>inferno:</c> links (invitations) the operating system hands
/// to the app, from wherever they come: the command line of the first start,
/// a second start (<c>ClientInstanceLock</c>, desktop), or an activation
/// (macOS, Android, iOS, <see cref="ListenTo"/>). A link waits until a screen
/// can take it: at a cold start the app is still starting, and between
/// signing out and the sign-in screen there is none. The screen that is up
/// decides what the link means there (<see cref="InviteLinkRoute"/>).
/// </summary>
/// <param name="post">Runs an action on the UI thread later; links arrive on any thread.</param>
public sealed class InviteLinkRouter(Action<Action> post, TimeProvider? timeProvider = null)
{
    /// <summary>
    /// The same link again this soon is the same click: a second start can
    /// bring the link the first one already has on its command line, and a
    /// double click starts twice. Opened twice, the main window would ask
    /// twice whether to sign out.
    /// </summary>
    internal static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private IInviteLinkScreen? _screen;
    private string? _waiting;
    private (string Text, DateTimeOffset At)? _lastReceived;

    /// <summary>
    /// The first <c>inferno:</c> link among command-line arguments, or null
    /// (Windows and Linux start the app with the clicked link as argument).
    /// </summary>
    public static string? LinkIn(IEnumerable<string>? arguments) =>
        arguments?.FirstOrDefault(InviteLink.IsLinkText)?.Trim();

    /// <summary>A link from the system; any thread.</summary>
    public void Receive(string text)
    {
        var now = _time.GetUtcNow();
        var key = InviteLink.NormalizeLinkText(text);
        lock (_gate)
        {
            if (_lastReceived is { } last &&
                string.Equals(last.Text, key, StringComparison.OrdinalIgnoreCase) &&
                now - last.At < RepeatWindow)
            {
                return;
            }

            _lastReceived = (key, now);
            _waiting = text;
        }

        post(DeliverWaiting);
    }

    /// <summary>
    /// Keeps <paramref name="text"/> for the next screen that attaches,
    /// without the same-click rule of <see cref="RepeatWindow"/>: the main
    /// window signs out to follow an invitation it has just received, and the
    /// sign-in screen after it applies the link.
    /// </summary>
    public void Hold(string text)
    {
        lock (_gate)
        {
            _waiting = text;
        }
    }

    /// <summary>The screen that takes links from now on; a link that waited is handed to it.</summary>
    public void Attach(IInviteLinkScreen screen)
    {
        lock (_gate)
        {
            _screen = screen;
        }

        post(DeliverWaiting);
    }

    /// <summary>Links wait again until the next screen attaches, unless another one already has.</summary>
    public void Detach(IInviteLinkScreen screen)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_screen, screen))
            {
                _screen = null;
            }
        }
    }

    /// <summary>
    /// Links an activation brings: macOS, Android and iOS hand an
    /// <c>inferno:</c> link to Avalonia, which raises it here, also for the
    /// link the app is being started with. Windows and Linux have no such
    /// feature (<paramref name="lifetime"/> is null); they pass the link on
    /// the command line.
    /// </summary>
    /// <param name="received">Runs after a link arrived (the desktop brings its window to the front).</param>
    public void ListenTo(IActivatableLifetime? lifetime, Action? received = null)
    {
        if (lifetime is null)
        {
            return;
        }

        lifetime.Activated += (_, args) =>
        {
            if (args is ProtocolActivatedEventArgs { Kind: ActivationKind.OpenUri } protocol)
            {
                Receive(protocol.Uri.OriginalString);
                received?.Invoke();
            }
        };
    }

    private void DeliverWaiting()
    {
        IInviteLinkScreen screen;
        string text;
        lock (_gate)
        {
            if (_screen is null || _waiting is null)
            {
                return;
            }

            screen = _screen;
            text = _waiting;
            _waiting = null;
        }

        _ = OpenAsync(screen, text);
    }

    private static async Task OpenAsync(IInviteLinkScreen screen, string text)
    {
        try
        {
            await screen.OpenInviteLinkAsync(text);
        }
        catch (Exception exception)
        {
            // The link itself is not logged: it carries the invite code.
            ClientLog.Warning(exception, "An invitation link could not be opened.");
        }
    }
}

/// <summary>A screen that takes invitation links: the sign-in screen or the main window.</summary>
public interface IInviteLinkScreen
{
    Task OpenInviteLinkAsync(string text);
}

/// <summary>What an invitation link does on the screen that is up.</summary>
public enum InviteLinkAction
{
    /// <summary>Signed out: the sign-in screen takes it over as if it had been pasted.</summary>
    Apply,

    /// <summary>Signed in to the server it invites to: there is nothing to follow.</summary>
    AlreadySignedIn,

    /// <summary>Signed in to another server: following it means signing out first.</summary>
    SignOutFirst,

    /// <summary>An <c>inferno:</c> link, but no invitation.</summary>
    NotAnInvitation
}

/// <param name="Action">What the screen does with the link.</param>
/// <param name="Link">The invitation; null when <see cref="Action"/> is <see cref="InviteLinkAction.NotAnInvitation"/>.</param>
public sealed record InviteLinkRoute(InviteLinkAction Action, InviteLink? Link)
{
    /// <param name="signedInServer">The server of the session, null on the sign-in screen.</param>
    public static InviteLinkRoute For(string text, Uri? signedInServer)
    {
        if (!InviteLink.TryParseLink(text, out var link) || link is null)
        {
            return new InviteLinkRoute(InviteLinkAction.NotAnInvitation, null);
        }

        if (signedInServer is null)
        {
            return new InviteLinkRoute(InviteLinkAction.Apply, link);
        }

        return new InviteLinkRoute(
            IsSameServer(link.ServerUri, signedInServer) ? InviteLinkAction.AlreadySignedIn : InviteLinkAction.SignOutFirst,
            link);
    }

    /// <summary>Host and port, the host as the invitation writes it (punycode, without brackets).</summary>
    private static bool IsSameServer(Uri invited, Uri signedIn) =>
        invited.Port == signedIn.Port &&
        string.Equals(invited.IdnHost, signedIn.IdnHost, StringComparison.OrdinalIgnoreCase);
}
