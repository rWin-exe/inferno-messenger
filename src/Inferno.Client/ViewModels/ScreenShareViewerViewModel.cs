using Inferno.Client.Localization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Services;

namespace Inferno.Client.ViewModels;

/// <summary>
/// Shows another member's screen share. The images are sealed with the key
/// of the call; they open only while this device is in the voice of the
/// room, and only an image newer than the last one shown is taken.
/// </summary>
public partial class ScreenShareViewerViewModel(InfernoApiClient api, VoiceService voice) : ViewModelBase
{
    public const string WaitingForKeyText = "Warte auf ein Bild, das der Schlüssel des Gesprächs öffnet …";

    public const string NoKeyText =
        "Kein Bild der Freigabe öffnet sich mit dem Schlüssel des Gesprächs. Bist du im Voice dieses Raums? Sonst verlasse Voice und tritt neu bei.";

    private Guid _channelId;
    private Guid _ownerId;
    private long? _noKeySinceTicks;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    [ObservableProperty]
    public partial Bitmap? Frame { get; set; }

    public bool HasFrame => Frame is not null;

    partial void OnFrameChanged(Bitmap? value) =>
        OnPropertyChanged(nameof(HasFrame));

    [ObservableProperty]
    public partial string Status { get; set; } = AppLocalization.Translate("Verbinde …");

    [ObservableProperty]
    public partial string OwnerName { get; set; } = string.Empty;

    public event Action? CloseRequested;

    public void Start(Guid channelId, Guid ownerId, string ownerName)
    {
        _channelId = channelId;
        _ownerId = ownerId;
        _noKeySinceTicks = null;
        OwnerName = ownerName;
        _cts = new CancellationTokenSource();
        _loop = LoopAsync(_cts.Token);
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_loop is not null)
        {
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
            }
        }

        Frame?.Dispose();
        Frame = null;
    }

    /// <summary>Failed polls in a row before the viewer gives up.</summary>
    internal const int MaxConsecutiveFailures = 8;

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        string? etag = null;
        var failures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ScreenShareFrameResult result;
                try
                {
                    result = await api.GetScreenShareFrameAsync(_channelId, etag, cancellationToken);
                    failures = 0;
                }
                catch (ApiException exception) when (exception.StatusCode == 429)
                {
                    // Throttled (e.g. a second viewer window): wait instead
                    // of ending the viewer.
                    await Task.Delay(500, cancellationToken);
                    continue;
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException &&
                    exception is not ApiException { StatusCode: 401 or 403 or 404 } &&
                    ++failures < MaxConsecutiveFailures)
                {
                    // One timeout or a gateway error used to freeze the
                    // viewer on its last frame for good.
                    Status = AppLocalization.Translate("Verbindung zur Freigabe unterbrochen – neuer Versuch …");
                    await Task.Delay(Math.Min(4000, 500 * failures), cancellationToken);
                    continue;
                }

                if (result.HasEnded)
                {
                    Status = AppLocalization.Translate("Die Freigabe wurde beendet.");
                    await Task.Delay(900, cancellationToken);
                    CloseRequested?.Invoke();
                    return;
                }

                if (result.Bytes is { } bytes)
                {
                    etag = result.ETag;
                    switch (voice.TryOpenScreenFrame(_ownerId, bytes, out var image))
                    {
                        case ScreenFrameOpen.Opened:
                            _noKeySinceTicks = null;
                            // Decoded off the UI thread and bounded: the sharer
                            // controls these bytes, including the size their
                            // header claims.
                            var bitmap = await Task.Run(() => SafeImageDecoder.TryDecode(image!, 3840), cancellationToken);
                            System.Security.Cryptography.CryptographicOperations.ZeroMemory(image);
                            if (bitmap is not null)
                            {
                                var previous = Frame;
                                Frame = bitmap;
                                previous?.Dispose();
                                Status = AppLocalization.Format("Live · {0}", OwnerName);
                            }

                            break;
                        case ScreenFrameOpen.NoKey:
                            // Right after joining, the newest image may still
                            // be sealed for the call as it was before. What
                            // keeps this device from the key of the call (in a
                            // private room: not being its member) the call's
                            // own status says; rejoining would not help there.
                            _noKeySinceTicks ??= Environment.TickCount64;
                            Status = voice.E2eeHasProblem
                                ? voice.E2eeStatusText
                                : AppLocalization.Translate(
                                    Environment.TickCount64 - _noKeySinceTicks < (long)VoiceE2eeManager.KeyWaitGrace.TotalMilliseconds
                                        ? WaitingForKeyText
                                        : NoKeyText);
                            break;
                        case ScreenFrameOpen.Stale:
                            break;
                    }
                }

                await Task.Delay(80, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Status = ErrorMessages.For(exception);
        }
    }
}
