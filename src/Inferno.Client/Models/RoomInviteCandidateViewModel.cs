using Inferno.Client.Localization;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

public sealed class RoomInviteCandidateViewModel
{
    public RoomInviteCandidateViewModel(UserSummaryDto user)
    {
        UserId = user.Id;
        Username = user.Username;
        DisplayName = user.DisplayName;
        Accent = user.Accent;
        IsOnline = user.IsOnline;
    }

    public Guid UserId { get; }
    public string Username { get; }
    public string DisplayName { get; }
    public string Accent { get; }
    public bool IsOnline { get; }
    public string Label => IsOnline
        ? DisplayName
        : AppLocalization.Format("{0} (offline)", DisplayName);
}
