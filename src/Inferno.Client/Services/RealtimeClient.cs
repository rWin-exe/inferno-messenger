using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.Client.Services;

public enum RealtimeState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting
}

public sealed class RealtimeClient(
    InfernoApiClient api,
    ServerTrust trust) : IVoiceKeyTransport, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>How often the keeper looks at the connection and its token.</summary>
    internal TimeSpan KeeperInterval { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// For tests: the client talks to a server in the same process (over
    /// long polling, the transport that goes through an HTTP handler).
    /// </summary>
    internal Func<HttpMessageHandler>? HandlerOverride { get; set; }

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(13),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30)
    ];

    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private HubConnection? _hub;

    /// <summary>
    /// How long a new connection may take to be registered on the server
    /// (<see cref="WhenRegisteredAsync"/>) before it counts as up anyway.
    /// </summary>
    internal static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Completes with the presence snapshot that ends the server's part of connecting.</summary>
    private TaskCompletionSource _registered = NewRegistration();

    // Set by ConnectAsync, cleared by DisconnectAsync: whether the user of
    // this client wants a connection. While it is set, the keeper brings a
    // connection back that could not be started or was closed.
    private volatile bool _wantConnected;
    private CancellationTokenSource? _keeper;

    // The access token the server last got from this client for the
    // connection (at its start, or with RenewAuthentication).
    private string? _hubToken;

    /// <summary>The server-side ID of the current realtime connection, if connected.</summary>
    public string? ConnectionId => _hub?.ConnectionId;
    private Uri? _hubUri;

    public RealtimeState State { get; private set; } = RealtimeState.Disconnected;
    public bool IsConnected => _hub?.State == HubConnectionState.Connected;

    public event Action<RealtimeState>? StateChanged;
    public event Action<MessageDto>? MessageReceived;
    public event Action<MessageDto>? MessageEdited;
    public event Action<Guid, Guid>? MessageDeleted;
    public event Action<PresenceSnapshotDto>? PresenceSnapshotReceived;
    public event Action<PresenceUserDto>? PresenceChanged;
    public event Action<Guid>? PresenceRemoved;
    public event Action<TypingDto>? TypingReceived;
    public event Action<ChannelDto>? ChannelCreated;
    public event Action<ChannelDto>? ChannelUpdated;
    public event Action<Guid>? ChannelDeleted;
    public event Action<Guid>? ChannelAccessChanged;
    public event Action<ScreenShareInfoDto>? ScreenShareStarted;
    public event Action<ScreenShareInfoDto>? ScreenShareStopped;

    /// <summary>This connection's voice session was taken over by the user's other device.</summary>
    public event Action<VoiceSessionReplacedDto>? VoiceSessionReplaced;
    public event Action<WhisperMessageDto>? WhisperReceived;
    public event Action<Guid, Guid>? WhisperDeleted;
    public event Action<WhisperMessageDto>? WhisperEdited;
    public event Action<WhisperConversationDto>? WhisperStarted;
    public event Action<WhisperTypingDto>? WhisperTypingReceived;
    public event Action<ReactionUpdateDto>? ReactionUpdated;
    public event Action<EncryptedReactionUpdateDto>? EncryptedReactionUpdated;

    public event Action<DisappearingTimerChangedDto>? DisappearingTimerChanged;
    public event Action<ReadStateDto>? ReadStateChanged;
    public event Action<VoiceKeyReceivedDto>? VoiceKeyReceived;
    public event Action<VoiceKeyRequestedDto>? VoiceKeyRequested;
    public event Action<ModerationNoticeDto>? ModerationNoticeReceived;
    public event Action<SecurityNoticeDto>? SecurityNoticeReceived;

    /// <summary>A kept security notice (its ID) was handled on one of the account's devices.</summary>
    public event Action<long>? SecurityNoticeHandled;

    /// <summary>A device of the account stored a new revision of a vault record.</summary>
    public event Action<VaultRecordChangedDto>? VaultRecordChanged;
    public event Action<string>? ForceLogout;

    /// <summary>A background job of the server started failing or works again; only administrators get it.</summary>
    public event Action<ServerJobStatusDto>? ServerStatusChanged;
    public event Action<string>? ConnectionError;
    public event Action? Reconnected;

    public void Configure(Uri baseUri)
    {
        _hubUri = new Uri(
            baseUri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + RealtimeNames.HubPath);
        var previous = _hub;
        _hub = BuildConnection();
        if (previous is not null)
        {
            _ = DisposeHubAsync(previous);
        }
    }

    /// <summary>
    /// Connects. If that fails (no network at start, the server is down),
    /// the error is reported and thrown, and the client keeps trying on its
    /// own until <see cref="DisconnectAsync"/>; a connection it brings up
    /// that way raises <see cref="Reconnected"/>.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        _wantConnected = true;
        StartKeeper();
        try
        {
            await StartAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            ConnectionError?.Invoke(ErrorMessages.For(exception));
            throw;
        }
    }

    /// <returns>True when this call brought the connection up; false when it was up or coming up already.</returns>
    private async Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            if (_hub is null)
            {
                throw new InvalidOperationException("Realtime client is not configured.");
            }

            if (_hub.State is HubConnectionState.Connected or HubConnectionState.Connecting or HubConnectionState.Reconnecting)
            {
                return false;
            }

            SetState(RealtimeState.Connecting);
            var registered = ArmRegistration();
            try
            {
                await _hub.StartAsync(cancellationToken);
            }
            catch
            {
                SetState(RealtimeState.Disconnected);
                throw;
            }

            await WhenRegisteredAsync(registered, cancellationToken);
            SetState(RealtimeState.Connected);
            return true;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private void StartKeeper()
    {
        if (_keeper is not null)
        {
            return;
        }

        var source = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _keeper, source, null) is not null)
        {
            source.Dispose();
            return;
        }

        _ = Task.Run(() => KeepConnectedAsync(source.Token));
    }

    /// <summary>
    /// Runs for the life of this client. SignalR reconnects a connection
    /// that broke, but not one that never came up or was closed for good;
    /// an app started without network stayed offline until someone pressed
    /// "reconnect". While connected, this also hands the server each new
    /// access token, so the connection does not end with the one it was
    /// opened with.
    /// </summary>
    private async Task KeepConnectedAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                var retrying = _wantConnected && State == RealtimeState.Disconnected;
                await Task.Delay(retrying ? RetryDelay(failures) : KeeperInterval, cancellationToken);
                if (!_wantConnected)
                {
                    failures = 0;
                    continue;
                }

                if (State != RealtimeState.Disconnected)
                {
                    failures = 0;
                    if (IsConnected)
                    {
                        await RenewAuthenticationAsync(cancellationToken);
                    }

                    continue;
                }

                try
                {
                    // Null: the session has ended (signed out elsewhere, the
                    // refresh token was refused). Nothing to reconnect with.
                    if (await api.GetValidAccessTokenAsync(cancellationToken) is null)
                    {
                        _wantConnected = false;
                        continue;
                    }

                    if (await StartAsync(cancellationToken))
                    {
                        failures = 0;
                        Reconnected?.Invoke();
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (HttpRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    // The token was refused before it expired: the session
                    // may have ended (this device was removed, or signed out
                    // elsewhere). Retrying with it went on until it expired,
                    // a quarter of an hour of "disconnected"; a refresh tells
                    // at once.
                    failures++;
                    ClientLog.Information("Reconnect attempt {Attempt} was refused; checking the session.", failures);
                    if (!await api.RefreshAfterRejectionAsync(cancellationToken))
                    {
                        _wantConnected = false;
                    }
                }
                catch (Exception exception)
                {
                    failures++;
                    ClientLog.Information(
                        "Reconnect attempt {Attempt} failed: {Reason}",
                        failures,
                        exception.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal static TimeSpan RetryDelay(int failures) =>
        RetryDelays[Math.Clamp(failures, 0, RetryDelays.Length - 1)];

    private async Task RenewAuthenticationAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Refreshes the token when it is about to expire.
            var token = await api.GetValidAccessTokenAsync(cancellationToken);
            var hub = _hub;
            if (token is null ||
                hub is null ||
                hub.State != HubConnectionState.Connected ||
                string.Equals(token, _hubToken, StringComparison.Ordinal))
            {
                return;
            }

            await hub.InvokeAsync(RealtimeNames.HubMethods.RenewAuthentication, token, cancellationToken);
            _hubToken = token;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Tried again at the next tick. If it never works, the server
            // closes the connection and SignalR reconnects with a new token.
            ClientLog.Warning(exception, "Could not renew the authentication of the realtime connection.");
        }
    }

    public async Task DisconnectAsync()
    {
        _wantConnected = false;
        if (_hub is null)
        {
            return;
        }

        try
        {
            await _hub.StopAsync();
        }
        catch (Exception)
        {
        }

        SetState(RealtimeState.Disconnected);
    }

    public Task SendMessageAsync(
        Guid channelId,
        string content,
        string? clientNonce,
        IReadOnlyList<Guid>? attachmentIds = null,
        string? encryptedContent = null,
        Guid? replyToMessageId = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(
            RealtimeNames.HubMethods.SendMessage,
            cancellationToken,
            channelId,
            content,
            clientNonce,
            attachmentIds,
            encryptedContent,
            replyToMessageId);

    public Task SendWhisperAsync(
        Guid conversationId,
        string content,
        string? clientNonce,
        IReadOnlyList<Guid>? attachmentIds = null,
        string? encryptedContent = null,
        Guid? replyToMessageId = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(
            RealtimeNames.HubMethods.SendWhisper,
            cancellationToken,
            conversationId,
            content,
            clientNonce,
            attachmentIds,
            encryptedContent,
            replyToMessageId);

    /// <summary>Read up to the given send time (server clock).</summary>
    public Task MarkReadUpToAsync(
        Guid targetId,
        bool isWhisper,
        DateTimeOffset readUpTo,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(
            RealtimeNames.HubMethods.MarkReadUpTo,
            cancellationToken,
            targetId,
            isWhisper,
            readUpTo);

    /// <summary>Several read states in one call; a mark without a time means "up to now".</summary>
    public Task MarkReadManyAsync(
        IReadOnlyList<ReadMarkDto> marks,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(
            RealtimeNames.HubMethods.MarkReadMany,
            cancellationToken,
            marks);

    public Task ToggleReactionAsync(
        Guid messageId,
        bool isWhisper,
        string emoji,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(
            RealtimeNames.HubMethods.ToggleReaction,
            cancellationToken,
            messageId,
            isWhisper,
            emoji);

    public Task DeleteWhisperAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.DeleteWhisper, cancellationToken, messageId);

    /// <summary>
    /// Sets this account's reaction to an encrypted message to an envelope,
    /// or takes it back (null).
    /// </summary>
    public Task SetEncryptedReactionAsync(Guid messageId, bool isWhisper, string? encryptedContent, CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.SetEncryptedReaction, cancellationToken, messageId, isWhisper, encryptedContent);

    /// <summary>Replaces a whisper with a new envelope (an edit).</summary>
    public Task EditWhisperAsync(Guid messageId, string encryptedContent, CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.EditWhisper, cancellationToken, messageId, encryptedContent);

    public Task StartWhisperTypingAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.StartWhisperTyping, cancellationToken, conversationId);

    public async Task<long?> PingAsync(CancellationToken cancellationToken = default)
    {
        if (_hub?.State != HubConnectionState.Connected)
        {
            return null;
        }

        return await InvokeAsync<long>(RealtimeNames.HubMethods.Ping, cancellationToken);
    }

    public Task EditMessageAsync(Guid messageId, string content, CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.EditMessage, cancellationToken, messageId, content);

    /// <summary>Replaces an encrypted message in a private room with a new envelope (an edit).</summary>
    public Task EditEncryptedMessageAsync(Guid messageId, string encryptedContent, CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.EditEncryptedMessage, cancellationToken, messageId, encryptedContent);

    public Task DeleteMessageAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.DeleteMessage, cancellationToken, messageId);

    public Task StartTypingAsync(Guid channelId, CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.StartTyping, cancellationToken, channelId);

    public Task SetStatusAsync(string status, CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.SetStatus, cancellationToken, status);

    public Task<VoiceTicketDto> JoinVoiceAsync(Guid channelId, CancellationToken cancellationToken = default) =>
        InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, cancellationToken, channelId);

    public Task LeaveVoiceAsync(CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(RealtimeNames.HubMethods.LeaveVoice, cancellationToken);

    /// <param name="keyMissing">This device holds no key of the call (it hears nothing, nobody hears it); everyone in the room is told.</param>
    public Task UpdateVoiceStateAsync(
        bool selfMuted,
        bool selfDeafened,
        bool keyMissing,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(
            RealtimeNames.HubMethods.UpdateVoiceState,
            cancellationToken,
            selfMuted,
            selfDeafened,
            keyMissing);

    public Task<VoicePeerDto[]> GetVoicePeersAsync(
        Guid channelId,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<VoicePeerDto[]>(
            RealtimeNames.HubMethods.GetVoicePeers,
            cancellationToken,
            channelId);

    public Task SendVoiceKeysAsync(
        Guid channelId,
        IReadOnlyList<VoiceKeyDeliveryDto> deliveries,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(
            RealtimeNames.HubMethods.SendVoiceKeys,
            cancellationToken,
            channelId,
            deliveries);

    public Task RequestVoiceKeyAsync(
        Guid channelId,
        string nonce,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<object?>(
            RealtimeNames.HubMethods.RequestVoiceKey,
            cancellationToken,
            channelId,
            nonce);

    private async Task<T> InvokeAsync<T>(
        string method,
        CancellationToken cancellationToken,
        params object?[] arguments)
    {
        var hub = _hub;
        if (hub is null || hub.State != HubConnectionState.Connected)
        {
            throw new ApiException(0, "connection_lost", "The connection is not ready.");
        }

        try
        {
            if (typeof(T) == typeof(object))
            {
                await hub.InvokeCoreAsync(method, arguments, cancellationToken);
                return default!;
            }

            return await hub.InvokeCoreAsync<T>(method, arguments, cancellationToken);
        }
        catch (HubException exception)
        {
            var code = HubError.ExtractCode(exception.Message);
            // Keep only the stable code in the error surface; the full SignalR
            // wrapper is an internal transport detail, not a user message.
            throw new ApiException(400, code, code);
        }
    }

    private static async Task DisposeHubAsync(HubConnection hub)
    {
        try
        {
            await hub.DisposeAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not dispose the previous realtime connection.");
        }
    }

    private HubConnection BuildConnection()
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(_hubUri!, options =>
            {
                options.Headers[InfernoInfo.ProtocolHeader] = InfernoApiClient.ProtocolValue;
                options.AccessTokenProvider = async () =>
                {
                    var token = await api.GetValidAccessTokenAsync() ?? string.Empty;
                    _hubToken = token;
                    return token;
                };
                if (HandlerOverride is { } handler)
                {
                    options.HttpMessageHandlerFactory = _ => handler();
                    options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                    return;
                }

                options.HttpMessageHandlerFactory = _ => trust.CreateHandler();
                options.WebSocketConfiguration = socket =>
                {
                    socket.RemoteCertificateValidationCallback = trust.ValidateCertificate;
                };
            })
            .AddJsonProtocol(options =>
            {
                options.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.PayloadSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
                options.PayloadSerializerOptions.PropertyNameCaseInsensitive = true;
            })
            .WithAutomaticReconnect(new ReconnectPolicy())
            .Build();

        hub.On<MessageDto>(RealtimeNames.ClientEvents.ReceiveMessage, message =>
            MessageReceived?.Invoke(message));
        hub.On<MessageDto>(RealtimeNames.ClientEvents.MessageEdited, message =>
            MessageEdited?.Invoke(message));
        hub.On<Guid, Guid>(RealtimeNames.ClientEvents.MessageDeleted, (channelId, messageId) =>
            MessageDeleted?.Invoke(channelId, messageId));
        hub.On<PresenceSnapshotDto>(RealtimeNames.ClientEvents.PresenceSnapshot, snapshot =>
        {
            PresenceSnapshotReceived?.Invoke(snapshot);
            Volatile.Read(ref _registered).TrySetResult();
        });
        hub.On<PresenceUserDto>(RealtimeNames.ClientEvents.PresenceChanged, user =>
            PresenceChanged?.Invoke(user));
        hub.On<Guid>(RealtimeNames.ClientEvents.PresenceRemoved, userId =>
            PresenceRemoved?.Invoke(userId));
        hub.On<TypingDto>(RealtimeNames.ClientEvents.Typing, typing =>
            TypingReceived?.Invoke(typing));
        hub.On<ChannelDto>(RealtimeNames.ClientEvents.ChannelCreated, channel =>
            ChannelCreated?.Invoke(channel));
        hub.On<ChannelDto>(RealtimeNames.ClientEvents.ChannelUpdated, channel =>
            ChannelUpdated?.Invoke(channel));
        hub.On<Guid>(RealtimeNames.ClientEvents.ChannelDeleted, channelId =>
            ChannelDeleted?.Invoke(channelId));
        hub.On<Guid>(RealtimeNames.ClientEvents.ChannelAccessChanged, channelId =>
            ChannelAccessChanged?.Invoke(channelId));
        hub.On<ScreenShareInfoDto>(RealtimeNames.ClientEvents.ScreenShareStarted, info =>
            ScreenShareStarted?.Invoke(info));
        hub.On<ScreenShareInfoDto>(RealtimeNames.ClientEvents.ScreenShareStopped, info =>
            ScreenShareStopped?.Invoke(info));
        hub.On<VoiceSessionReplacedDto>(RealtimeNames.ClientEvents.VoiceSessionReplaced, replaced =>
            VoiceSessionReplaced?.Invoke(replaced));
        hub.On<WhisperMessageDto>(RealtimeNames.ClientEvents.ReceiveWhisper, message =>
            WhisperReceived?.Invoke(message));
        hub.On<Guid, Guid>(RealtimeNames.ClientEvents.WhisperDeleted, (conversationId, messageId) =>
            WhisperDeleted?.Invoke(conversationId, messageId));
        hub.On<WhisperMessageDto>(RealtimeNames.ClientEvents.WhisperEdited, message =>
            WhisperEdited?.Invoke(message));
        hub.On<WhisperConversationDto>(RealtimeNames.ClientEvents.WhisperStarted, conversation =>
            WhisperStarted?.Invoke(conversation));
        hub.On<WhisperTypingDto>(RealtimeNames.ClientEvents.WhisperTyping, typing =>
            WhisperTypingReceived?.Invoke(typing));
        hub.On<ReactionUpdateDto>(RealtimeNames.ClientEvents.ReactionUpdated, update =>
            ReactionUpdated?.Invoke(update));
        hub.On<EncryptedReactionUpdateDto>(RealtimeNames.ClientEvents.EncryptedReactionUpdated, update =>
            EncryptedReactionUpdated?.Invoke(update));
        hub.On<DisappearingTimerChangedDto>(RealtimeNames.ClientEvents.DisappearingTimerChanged, change =>
            DisappearingTimerChanged?.Invoke(change));
        hub.On<ReadStateDto>(RealtimeNames.ClientEvents.ReadStateChanged, update =>
            ReadStateChanged?.Invoke(update));
        hub.On<VoiceKeyReceivedDto>(RealtimeNames.ClientEvents.VoiceKeyReceived, message =>
            VoiceKeyReceived?.Invoke(message));
        hub.On<VoiceKeyRequestedDto>(RealtimeNames.ClientEvents.VoiceKeyRequested, message =>
            VoiceKeyRequested?.Invoke(message));
        hub.On<ModerationNoticeDto>(RealtimeNames.ClientEvents.ModerationNotice, notice =>
            ModerationNoticeReceived?.Invoke(notice));
        hub.On<SecurityNoticeDto>(RealtimeNames.ClientEvents.SecurityNotice, notice =>
            SecurityNoticeReceived?.Invoke(notice));
        hub.On<long>(RealtimeNames.ClientEvents.SecurityNoticeHandled, noticeId =>
            SecurityNoticeHandled?.Invoke(noticeId));
        hub.On<VaultRecordChangedDto>(RealtimeNames.ClientEvents.VaultRecordChanged, change =>
            VaultRecordChanged?.Invoke(change));
        hub.On<string>(RealtimeNames.ClientEvents.ForceLogout, reason =>
            ForceLogout?.Invoke(reason));
        hub.On<ServerJobStatusDto>(RealtimeNames.ClientEvents.ServerStatusChanged, job =>
            ServerStatusChanged?.Invoke(job));

        hub.Reconnecting += _ =>
        {
            ArmRegistration();
            SetState(RealtimeState.Reconnecting);
            return Task.CompletedTask;
        };
        hub.Reconnected += async _ =>
        {
            await WhenRegisteredAsync(Volatile.Read(ref _registered).Task, CancellationToken.None);
            SetState(RealtimeState.Connected);
            Reconnected?.Invoke();
        };
        hub.Closed += error =>
        {
            Volatile.Read(ref _registered).TrySetResult();
            SetState(RealtimeState.Disconnected);
            if (error is not null)
            {
                ClientLog.Warning(error, "The realtime connection closed with an error.");
                ConnectionError?.Invoke(ErrorMessages.For(error));
            }
            return Task.CompletedTask;
        };

        return hub;
    }

    private static TaskCompletionSource NewRegistration() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task ArmRegistration()
    {
        var registration = NewRegistration();
        Volatile.Write(ref _registered, registration);
        return registration.Task;
    }

    /// <summary>
    /// The handshake completes before the server has registered the
    /// connection for its account's events; the presence snapshot comes
    /// after. Reloading state (and so <see cref="Reconnected"/>) before it
    /// lost what happened in between: a room created then, a message sent
    /// then, appeared nowhere until the next reload.
    /// </summary>
    private static async Task WhenRegisteredAsync(Task registered, CancellationToken cancellationToken)
    {
        try
        {
            await registered.WaitAsync(RegistrationTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            ClientLog.Warning("The server did not confirm the realtime connection within {Timeout}; going on without.", RegistrationTimeout);
        }
    }

    private void SetState(RealtimeState state)
    {
        if (State == state)
        {
            return;
        }

        var previous = State;
        State = state;
        ClientLog.Information("Realtime connection state: {Previous} -> {State}", previous, state);
        StateChanged?.Invoke(state);
    }

    public async ValueTask DisposeAsync()
    {
        _wantConnected = false;
        if (Interlocked.Exchange(ref _keeper, null) is { } keeper)
        {
            keeper.Cancel();
            keeper.Dispose();
        }

        if (_hub is not null)
        {
            await _hub.DisposeAsync();
            _hub = null;
        }

        _connectLock.Dispose();
    }

    private sealed class ReconnectPolicy : IRetryPolicy
    {
        private static readonly TimeSpan[] Delays =
        [
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(8),
            TimeSpan.FromSeconds(13),
            TimeSpan.FromSeconds(20)
        ];

        public TimeSpan? NextRetryDelay(RetryContext retryContext)
        {
            if (retryContext.PreviousRetryCount >= Delays.Length)
            {
                return TimeSpan.FromSeconds(30);
            }

            return Delays[retryContext.PreviousRetryCount];
        }
    }
}
