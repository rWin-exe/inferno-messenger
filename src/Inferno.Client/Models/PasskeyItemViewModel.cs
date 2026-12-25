using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

public sealed partial class PasskeyItemViewModel : ObservableObject
{
    public PasskeyItemViewModel(PasskeySummaryDto passkey, ICommand removeCommand)
    {
        Id = passkey.Id;
        Nickname = passkey.Nickname;
        CreatedAt = passkey.CreatedAt;
        LastUsedAt = passkey.LastUsedAt;
        RemoveCommand = removeCommand;
    }

    public Guid Id { get; }
    public string Nickname { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset? LastUsedAt { get; }
    public string CreatedLabel => AppLocalization.Format("angelegt {0}", CreatedAt.ToLocalTime().ToString("dd.MM.yyyy"));
    public string LastUsedLabel => LastUsedAt is null
        ? AppLocalization.Translate("noch nicht verwendet")
        : AppLocalization.Format("zuletzt {0}", LastUsedAt.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
    public ICommand RemoveCommand { get; }

    /// <summary>
    /// The first click arms the removal, the second performs it: a passkey
    /// removed by a stray click is gone for good.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveLabel))]
    public partial bool IsConfirmingRemoval { get; set; }

    public string RemoveLabel => AppLocalization.Translate(IsConfirmingRemoval ? "Wirklich entfernen?" : "Entfernen");
}
