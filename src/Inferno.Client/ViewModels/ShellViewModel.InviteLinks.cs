using Inferno.Client.Localization;
using Inferno.Client.Services;

namespace Inferno.Client.ViewModels;

/// <summary>
/// An invitation link opened while signed in (<see cref="InviteLinkRouter"/>).
/// There is no account to create here: for the server the app is on it says
/// so; for another server it offers to sign out, and the sign-in screen that
/// follows takes the invitation over.
/// </summary>
public partial class ShellViewModel : IInviteLinkScreen
{
    public const string AlreadySignedInText = "Du bist schon auf diesem Server angemeldet.";

    public const string OtherServerInvitationText =
        "Die Einladung ist für {0}, du bist aber auf einem anderen Server angemeldet. Um ihr zu folgen, musst du dich hier zuerst abmelden.";

    /// <summary>The question about signing out is open; another link meanwhile would stack a second one on it.</summary>
    private bool _askingAboutInvitation;

    public async Task OpenInviteLinkAsync(string text)
    {
        var route = InviteLinkRoute.For(text, _session.ServerUri);
        switch (route.Action)
        {
            case InviteLinkAction.AlreadySignedIn:
                ShowToast(AlreadySignedInText);
                break;
            case InviteLinkAction.SignOutFirst:
                await OfferSignOutForInvitationAsync(text, route.Link!);
                break;
            case InviteLinkAction.Apply:
                // The session has just ended (expired, signed out elsewhere)
                // and this window is on its way out: the sign-in screen after
                // it applies the link.
                _inviteLinks.Hold(text);
                break;
            default:
                ShowToast(LoginViewModel.NoInvitationLinkText, error: true);
                break;
        }
    }

    private async Task OfferSignOutForInvitationAsync(string text, InviteLink link)
    {
        if (_askingAboutInvitation)
        {
            return;
        }

        _askingAboutInvitation = true;
        try
        {
            _dialogs.ActivateOwner();
            var signOut = await _dialogs.ConfirmAsync(
                AppLocalization.Translate("Einladung zu einem anderen Server"),
                AppLocalization.Format(OtherServerInvitationText, link.ServerUri.Authority),
                AppLocalization.Translate("Abmelden"));
            if (!signOut || _detached)
            {
                return;
            }

            // Not routed back here while signing out: the link waits for the
            // sign-in screen, which applies it like a pasted invitation.
            _inviteLinks.Detach(this);
            _inviteLinks.Hold(text);
            await SignOutAsync(revokeServerSession: true);
        }
        finally
        {
            _askingAboutInvitation = false;
        }
    }
}
