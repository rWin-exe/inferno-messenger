using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;

namespace Inferno.Client.ViewModels;

public partial class ShellViewModel
{
    private async Task OpenSearchResultAsync(SearchResultViewModel result)
    {
        if (result.IsWhisper)
        {
            await OpenWhisperSearchResultAsync(result);
        }
        else
        {
            await OpenRoomSearchResultAsync(result);
        }
    }

    private async Task OpenRoomSearchResultAsync(SearchResultViewModel result)
    {
        if (!_roomMap.TryGetValue(result.ChannelId, out var room))
        {
            await LoadRoomsAsync();
            if (!_roomMap.TryGetValue(result.ChannelId, out room))
            {
                ShowToast("Der Raum ist nicht mehr verfügbar.", error: true);
                return;
            }
        }

        OpenRoom(room);
        _historyCts?.Cancel();
        _historyCts?.Dispose();
        var cts = new CancellationTokenSource();
        _historyCts = cts;
        var conversation = $"room:{room.Id:D}";
        bool BelongsHere(MessageViewModel existing) => !existing.IsWhisper && existing.ChannelId == room.Id;
        var shownBeforeLoad = Messages.Where(BelongsHere).Select(message => message.Id).ToHashSet();
        IsLoadingMessages = true;

        try
        {
            var page = await _api.GetMessagesAsync(
                room.Id,
                result.SentAt.AddTicks(1),
                50,
                cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            var loaded = new List<MessageViewModel>(page.Messages.Count);
            await _e2ee.PrepareSenderKeysAsync(page.Messages);
            foreach (var message in page.Messages)
            {
                if (_deletedWhileArriving.Consume(message.Id))
                {
                    continue;
                }

                loaded.Add(await CreateMessageViewModelAsync(message));
            }

            if (cts.IsCancellationRequested || IsWhisperActive || SelectedRoom?.Id != room.Id)
            {
                return;
            }

            // Like a normal load: unsent messages of this room stay, reply
            // previews are resolved, replayed envelopes are marked.
            ReplaceHistory(loaded, BelongsHere, shownBeforeLoad, conversation);
            ResolveReplyPreviews(Messages);
            HasMoreMessages = page.HasMore;
            HasNewerMessages = true;
            UpdateDayDividers();
            IsChatEmpty = Messages.Count == 0;
            if (Messages.All(message => message.Id != result.Id))
            {
                ShowToast("Die Treffernachricht ist nicht mehr im Verlauf enthalten.", error: true);
            }
            else
            {
                _ = HighlightMessageAsync(result.Id);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by another load. A timeout is cancelled as well, but
            // not by us: it is an error like any other and is reported below.
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            if (ReferenceEquals(_historyCts, cts))
            {
                IsLoadingMessages = false;
            }
        }

        // What follows the hit, so it is not the last thing on screen.
        if (!cts.IsCancellationRequested && HasNewerMessages)
        {
            await LoadNewerAsync();
        }
    }

    private async Task OpenWhisperSearchResultAsync(SearchResultViewModel result)
    {
        if (!_whisperMap.TryGetValue(result.ConversationId, out var whisper))
        {
            await LoadWhispersAsync();
            if (!_whisperMap.TryGetValue(result.ConversationId, out whisper))
            {
                ShowToast("Die Flüsterunterhaltung ist nicht mehr verfügbar.", error: true);
                return;
            }
        }

        SelectWhisper(whisper);
        _whisperHistoryCts?.Cancel();
        _whisperHistoryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _whisperHistoryCts = cts;
        var conversation = $"whisper:{whisper.Id:D}";
        bool BelongsHere(MessageViewModel existing) => existing.WhisperConversationId == whisper.Id;
        var shownBeforeLoad = Messages.Where(BelongsHere).Select(message => message.Id).ToHashSet();
        IsLoadingMessages = true;

        try
        {
            var page = await _api.GetWhisperMessagesAsync(
                whisper.Id,
                result.SentAt.AddTicks(1),
                50,
                cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            var loaded = new List<MessageViewModel>(page.Messages.Count);
            await _e2ee.PrepareSenderKeysAsync(page.Messages);
            foreach (var message in page.Messages)
            {
                if (_deletedWhileArriving.Consume(message.Id))
                {
                    continue;
                }

                loaded.Add(await CreateWhisperMessageViewModelAsync(message));
            }

            if (cts.IsCancellationRequested || !IsWhisperActive || SelectedWhisper?.Id != whisper.Id)
            {
                return;
            }

            ReplaceHistory(loaded, BelongsHere, shownBeforeLoad, conversation);
            ResolveReplyPreviews(Messages);
            HasMoreMessages = page.HasMore;
            HasNewerMessages = true;
            UpdateDayDividers();
            IsChatEmpty = Messages.Count == 0;
            if (Messages.All(message => message.Id != result.Id))
            {
                ShowToast("Die Treffernachricht ist nicht mehr im Verlauf enthalten.", error: true);
            }
            else
            {
                _ = HighlightMessageAsync(result.Id);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by another load. A timeout is cancelled as well, but
            // not by us: it is an error like any other and is reported below.
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            if (ReferenceEquals(_whisperHistoryCts, cts))
            {
                IsLoadingMessages = false;
            }
        }

        if (!cts.IsCancellationRequested && HasNewerMessages)
        {
            await LoadNewerAsync();
        }
    }

    /// <summary>
    /// The list shows an older part of the conversation (after jumping to a
    /// search hit) and newer messages follow that are not loaded. Live
    /// messages are then not added at the end, where they would sit after a
    /// gap; they come with the newer pages or with "Zu den neuesten".
    /// </summary>
    [ObservableProperty]
    public partial bool HasNewerMessages { get; set; }

    /// <summary>The newest message of the list the server has stored.</summary>
    private MessageViewModel? NewestStoredMessage() =>
        Messages.LastOrDefault(message => !message.IsPending && !message.IsFailed);

    [RelayCommand]
    private async Task LoadNewerAsync()
    {
        if (!HasNewerMessages || IsLoadingMessages)
        {
            return;
        }

        if (NewestStoredMessage() is not { } newest)
        {
            // Nothing stored to continue from.
            await JumpToLatestAsync();
            return;
        }

        var generation = _historyGeneration;
        IsLoadingMessages = true;
        try
        {
            var shown = Messages.Select(message => message.Id).ToHashSet();
            var newer = new List<MessageViewModel>();
            bool hasMore;
            string readKey;
            if (IsWhisperActive && SelectedWhisper is { } whisper)
            {
                readKey = $"whisper:{whisper.Id:D}";
                var page = await _api.GetWhisperMessagesAfterAsync(
                    whisper.Id,
                    newest.SentAt,
                    newest.Id,
                    _session.Limits.MessagePageSize);
                await _e2ee.PrepareSenderKeysAsync(page.Messages);
                foreach (var message in page.Messages)
                {
                    if (!_deletedWhileArriving.Consume(message.Id) && !shown.Contains(message.Id))
                    {
                        newer.Add(await CreateWhisperMessageViewModelAsync(message));
                    }
                }

                hasMore = page.HasMore;
            }
            else if (!IsWhisperActive && SelectedRoom is { } room)
            {
                readKey = $"room:{room.Id:D}";
                var page = await _api.GetMessagesAfterAsync(
                    room.Id,
                    newest.SentAt,
                    newest.Id,
                    _session.Limits.MessagePageSize);
                await _e2ee.PrepareSenderKeysAsync(page.Messages);
                foreach (var message in page.Messages)
                {
                    if (!_deletedWhileArriving.Consume(message.Id) && !shown.Contains(message.Id))
                    {
                        newer.Add(await CreateMessageViewModelAsync(message));
                    }
                }

                hasMore = page.HasMore;
            }
            else
            {
                return;
            }

            // Switched or reloaded meanwhile: the page belongs to the old list.
            if (generation != _historyGeneration)
            {
                return;
            }

            // Right after the newest stored message, before unsent ones.
            var index = Messages.IndexOf(newest) + 1;
            foreach (var message in newer)
            {
                MarkIfReplayed(message, Messages);
                Messages.Insert(index++, message);
            }

            HasNewerMessages = hasMore;
            ResolveReplyPreviews(Messages);
            UpdateDayDividers();
            MarkShownConversationRead(readKey);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            if (generation == _historyGeneration)
            {
                IsLoadingMessages = false;
            }
        }
    }

    /// <summary>Leaves an older part of the conversation for its newest messages.</summary>
    [RelayCommand]
    private async Task JumpToLatestAsync()
    {
        if (IsWhisperActive && SelectedWhisper is { } whisper)
        {
            await LoadWhisperAsync(whisper);
        }
        else if (!IsWhisperActive && SelectedRoom is { } room)
        {
            await LoadRoomAsync(room);
        }
    }

    private async Task HighlightMessageAsync(Guid messageId)
    {
        var message = Messages.FirstOrDefault(item => item.Id == messageId);
        if (message is null)
        {
            return;
        }

        message.IsHighlighted = true;
        await Task.Delay(TimeSpan.FromSeconds(7));
        message.IsHighlighted = false;
    }
}
