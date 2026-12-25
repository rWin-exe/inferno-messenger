using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;

namespace Inferno.Client.ViewModels;

/// <summary>
/// Search in the open conversation. A public room is searched by the server;
/// a whisper or a private room on this device (<see cref="ConversationSearch"/>):
/// its history is loaded, opened and searched here, with progress, and can
/// be stopped. Results appear while it runs.
/// </summary>
public partial class SearchViewModel(InfernoApiClient api, E2eeService e2ee, AppSession session) : ViewModelBase
{
    private RoomItemViewModel? _room;
    private WhisperItemViewModel? _whisper;
    private ConversationSearch? _local;
    private CancellationTokenSource? _localRun;

    [ObservableProperty]
    public partial ObservableCollection<SearchResultViewModel> Results { get; set; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Title { get; set; } = AppLocalization.Translate("Nachrichten durchsuchen");

    /// <summary>Where this search looks and who sees the query.</summary>
    [ObservableProperty]
    public partial string Hint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Status { get; set; } = AppLocalization.Translate("Mindestens 2 Zeichen eingeben.");

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>The history is being loaded and searched on the device; it can be stopped.</summary>
    [ObservableProperty]
    public partial bool IsSearchingLocally { get; set; }

    [ObservableProperty]
    public partial bool HasSearched { get; set; }

    public bool HasResults => Results.Count > 0;
    public bool ShowEmpty => HasSearched && !HasResults && !IsSearchingLocally;
    public event Action? CloseRequested;
    public event Action<SearchResultViewModel>? ResultActivated;

    /// <summary>The run of the last local search, for tests.</summary>
    internal Task? LocalRun { get; private set; }

    public const string LocalHintText =
        "Verschlüsselt: Die App lädt den Verlauf und durchsucht ihn auf diesem Gerät. Der Suchbegriff verlässt das Gerät nicht.";

    public const string ServerHintText =
        "Öffentlicher Raum: Der Server durchsucht ihn.";

    public void Initialize(RoomItemViewModel? room, WhisperItemViewModel? whisper)
    {
        // Whatever an earlier search opened is not kept for the next one.
        StopLocalSearch();
        _local = null;
        Results.Clear();
        HasSearched = false;
        Status = AppLocalization.Translate("Mindestens 2 Zeichen eingeben.");
        NotifyResults();

        _room = room;
        _whisper = whisper;
        Title = whisper is not null
            ? AppLocalization.Format("Flüstern mit {0}", whisper.DisplayName)
            : room is not null
                ? AppLocalization.Format("Suche in #{0}", room.Name)
                : AppLocalization.Translate("Nachrichten durchsuchen");
        if (whisper is not null)
        {
            _local = new ConversationSearch(ConversationSearchPages.ForWhisper(api, e2ee, session, whisper.Id, whisper.OtherUserId));
        }
        else if (room is { IsPrivate: true })
        {
            _local = new ConversationSearch(ConversationSearchPages.ForRoom(api, e2ee, session, room.Id));
        }

        Hint = AppLocalization.Translate(_local is not null ? LocalHintText : ServerHintText);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var query = Query.Trim();
        if (query.Length < 2)
        {
            StopLocalSearch();
            Status = AppLocalization.Translate("Mindestens 2 Zeichen eingeben.");
            Results.Clear();
            HasSearched = false;
            NotifyResults();
            return;
        }

        if (_local is { } local)
        {
            StartLocalSearch(local, query);
            return;
        }

        IsBusy = true;
        Status = AppLocalization.Translate("Suche …");
        try
        {
            Results.Clear();
            if (_room is not null)
            {
                var messages = await api.SearchChannelMessagesAsync(_room.Id, query);
                foreach (var message in messages)
                {
                    AddResult(new SearchResultViewModel(message));
                }
            }

            HasSearched = true;
            Status = Results.Count == 0
                ? AppLocalization.Translate("Keine Treffer.")
                : AppLocalization.Format("{0} Treffer", Results.Count);
            NotifyResults();
        }
        catch (Exception exception)
        {
            Status = ErrorMessages.For(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Shows the hits among what is already opened at once, then loads and
    /// opens older pages until the history is complete or the search is
    /// stopped. A new query restarts it on what is loaded so far.
    /// </summary>
    private void StartLocalSearch(ConversationSearch local, string query)
    {
        StopLocalSearch();
        var run = new CancellationTokenSource();
        _localRun = run;
        Results.Clear();
        foreach (var entry in local.Find(query))
        {
            AddResult(LocalResult(entry));
        }

        HasSearched = true;
        IsSearchingLocally = !local.IsComplete;
        ShowLocalProgress(local);
        NotifyResults();
        LocalRun = RunLocalSearchAsync(local, query, run);
    }

    private async Task RunLocalSearchAsync(ConversationSearch local, string query, CancellationTokenSource run)
    {
        try
        {
            while (!local.IsComplete)
            {
                var hits = await local.LoadOlderAsync(query, run.Token);
                if (run.IsCancellationRequested)
                {
                    return;
                }

                foreach (var entry in hits)
                {
                    AddResult(LocalResult(entry));
                }

                ShowLocalProgress(local);
                NotifyResults();
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_localRun, run))
            {
                Status = AppLocalization.Format(
                    "Suche unterbrochen nach {0} Nachrichten: {1}",
                    local.Examined,
                    ErrorMessages.For(exception));
            }
        }
        finally
        {
            if (ReferenceEquals(_localRun, run))
            {
                IsSearchingLocally = false;
                NotifyResults();
            }
        }
    }

    private void ShowLocalProgress(ConversationSearch local)
    {
        Status = local.IsComplete
            ? Results.Count == 0
                ? AppLocalization.Format("Keine Treffer in {0} Nachrichten.", local.Examined)
                : AppLocalization.Format("{0} Treffer in {1} Nachrichten.", Results.Count, local.Examined)
            : AppLocalization.Format("Durchsucht: {0} Nachrichten · {1} Treffer", local.Examined, Results.Count);
    }

    /// <summary>Stops loading older history; what is found so far stays.</summary>
    [RelayCommand]
    private void CancelSearch()
    {
        if (!IsSearchingLocally || _local is not { } local)
        {
            return;
        }

        StopLocalSearch();
        IsSearchingLocally = false;
        Status = AppLocalization.Format("Angehalten nach {0} Nachrichten · {1} Treffer", local.Examined, Results.Count);
        NotifyResults();
    }

    private void StopLocalSearch()
    {
        _localRun?.Cancel();
        _localRun?.Dispose();
        _localRun = null;
        IsSearchingLocally = false;
    }

    private SearchResultViewModel LocalResult(ConversationSearch.Entry entry) =>
        new(entry, _room?.Id ?? Guid.Empty, _whisper?.Id);

    private void AddResult(SearchResultViewModel result)
    {
        result.OpenCommand = new RelayCommand(() =>
        {
            ResultActivated?.Invoke(result);
            Close();
        });
        Results.Add(result);
    }

    private void NotifyResults()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowEmpty));
    }

    [RelayCommand]
    private void Close()
    {
        // Nothing opened for the search stays in memory once it is closed.
        StopLocalSearch();
        _local?.Clear();
        Results.Clear();
        NotifyResults();
        CloseRequested?.Invoke();
    }

    partial void OnQueryChanged(string value) => OnPropertyChanged(nameof(ShowEmpty));

    partial void OnIsSearchingLocallyChanged(bool value) => OnPropertyChanged(nameof(ShowEmpty));
}
