using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;

namespace Inferno.Client.ViewModels;

public partial class ScreenShareSetupViewModel(WindowCaptureService windows) : ViewModelBase
{
    [ObservableProperty]
    public partial ObservableCollection<ScreenShareSourceOption> Sources { get; set; } = [];

    [ObservableProperty]
    public partial ScreenShareSourceOption? SelectedSource { get; set; }

    [ObservableProperty]
    public partial int SelectedFps { get; set; } = 5;

    [ObservableProperty]
    public partial int SelectedWidth { get; set; } = 1280;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    public IReadOnlyList<int> FpsOptions { get; } = [5, 10, 15];
    public IReadOnlyList<int> WidthOptions { get; } = [960, 1280, 1600];
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public event Action<ScreenCaptureOptions?>? CloseRequested;

    public async Task InitializeAsync()
    {
        if (Sources.Count > 0)
        {
            return;
        }

        IsLoading = true;
        ErrorMessage = string.Empty;
        try
        {
            var list = await windows.ListSourcesAsync();
            Sources.Clear();
            foreach (var source in list)
            {
                Sources.Add(source);
            }

            SelectedSource = Sources.FirstOrDefault();
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void Start()
    {
        if (SelectedSource is null)
        {
            ErrorMessage = AppLocalization.Translate("Bitte wähle eine Quelle.");
            return;
        }

        CloseRequested?.Invoke(new ScreenCaptureOptions(
            SelectedFps,
            SelectedWidth,
            SelectedSource.Region,
            SelectedSource.Label,
            SelectedSource.X11WindowId));
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(null);

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));
}
