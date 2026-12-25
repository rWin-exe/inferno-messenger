using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Inferno.Client.Models;

public sealed partial class ReactionViewModel : ObservableObject
{
    public ReactionViewModel(string emoji, int count, bool reactedByMe, ICommand? toggleCommand)
    {
        Emoji = emoji;
        Count = count;
        ReactedByMe = reactedByMe;
        ToggleCommand = toggleCommand;
    }

    public string Emoji { get; }
    public int Count { get; }
    public bool ReactedByMe { get; }
    public ICommand? ToggleCommand { get; }
    public string DisplayText => $"{Emoji} {Count}";
}
