using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Text.Json;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Services;

public sealed class InfernoApiClient(
    AppSession session,
    ServerTrust trust,
    SessionStore sessionStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// How long an upload may make no progress before it is given up. The
    /// client-wide request timeout does not fit uploads: it covers the whole
    /// request body, so a large file on a slow uplink always failed.
    /// </summary>
    internal static readonly TimeSpan UploadIdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Serializes every refresh-token rotation in the process, across all
    /// client instances. A notification quick reply builds its own client;
    /// had it rotated the stored token while the app's client was rotating the
    /// same one, the server would have seen the token twice, taken it for
    /// theft and signed the account out everywhere.
    /// </summary>
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);

    /// <summary>
    /// The refresh whose answer has not arrived yet, guarded by
    /// <see cref="RefreshGate"/>. Retrying the same token with the same
    /// attempt ID lets the server reissue it if it had already rotated it.
    /// </summary>
    private static (string Token, string AttemptId)? s_pendingRefresh;

    private static string AttemptIdFor(string refreshToken)
    {
        if (s_pendingRefresh is { } pending && string.Equals(pending.Token, refreshToken, StringComparison.Ordinal))
        {
            return pending.AttemptId;
        }

        var attemptId = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        s_pendingRefresh = (refreshToken, attemptId);
        return attemptId;
    }
    private HttpClient? _http;
    private HttpClient? _uploadHttp;
    private Uri? _baseUri;

    public Uri? BaseUri => _baseUri;

    public void Configure(Uri baseUri) => Configure(baseUri, trust.CreateHandler());

    /// <summary>For tests: the client talks to a server that runs in the same process.</summary>
    internal void Configure(Uri baseUri, HttpMessageHandler handler)
    {
        var authority = baseUri.GetLeftPart(UriPartial.Authority);
        _baseUri = new Uri(authority.TrimEnd('/') + "/");
        _uploadHttp?.Dispose();
        _http?.Dispose();
        _http = new HttpClient(handler)
        {
            BaseAddress = _baseUri,
            Timeout = TimeSpan.FromSeconds(60),

            // For the few calls that let HttpClient buffer the whole body.
            MaxResponseContentBufferSize = ResponseLimits.MaxJsonBytes
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Add(InfernoInfo.ProtocolHeader, ProtocolValue);

        // Same connections and certificate pinning, but no overall deadline;
        // uploads are bounded by UploadIdleTimeout instead.
        _uploadHttp = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = _baseUri,
            Timeout = Timeout.InfiniteTimeSpan
        };
        _uploadHttp.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _uploadHttp.DefaultRequestHeaders.Add(InfernoInfo.ProtocolHeader, ProtocolValue);
    }

    private static string UserAgent => $"Inferno/{InfernoInfo.Version}";

    /// <summary>The value of <see cref="InfernoInfo.ProtocolHeader"/> this build sends.</summary>
    public static string ProtocolValue { get; } =
        InfernoInfo.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The server's description. Throws <see cref="ProtocolMismatchException"/>
    /// when it speaks another protocol than this app: nothing else would work.
    /// </summary>
    public async Task<ServerInfoDto> GetServerInfoAsync(CancellationToken cancellationToken = default)
    {
        var response = await Http.GetAsync("api/server/info", cancellationToken);
        var info = await ReadAsync<ServerInfoDto>(response, cancellationToken);
        if (info.ProtocolVersion != InfernoInfo.ProtocolVersion)
        {
            throw new ProtocolMismatchException(info.ProtocolVersion, info.Version);
        }

        return info;
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        var response = await Http.PostAsJsonAsync("api/auth/login", request, JsonOptions, cancellationToken);
        return await ReadAsync<AuthResponse>(response, cancellationToken);
    }

    public async Task<AuthResponse> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default)
    {
        var response = await Http.PostAsJsonAsync("api/auth/register", request, JsonOptions, cancellationToken);
        return await ReadAsync<AuthResponse>(response, cancellationToken);
    }

    /// <summary>
    /// Exchanges a stored refresh token for a new session (auto sign-in,
    /// notification replies). If the stored session was rotated by someone
    /// else in the meantime, its newer token is used instead, and the rotated
    /// token is written back at once: the old one is spent the moment the
    /// server answers.
    /// </summary>
    public async Task<AuthResponse> RefreshSessionAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        await RefreshGate.WaitAsync(cancellationToken);
        try
        {
            var stored = sessionStore.Load();
            var sameServer = stored is not null &&
                             _baseUri is not null &&
                             string.Equals(stored.ServerUrl, _baseUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
            if (sameServer && !string.IsNullOrWhiteSpace(stored!.RefreshToken))
            {
                refreshToken = stored.RefreshToken;
            }

            // Not tied to the caller's token: once the server rotates, the
            // answer must be read and stored, or the session is lost.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await Http.PostAsJsonAsync(
                "api/auth/refresh",
                new RefreshRequest(refreshToken, AttemptIdFor(refreshToken)),
                JsonOptions,
                timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                s_pendingRefresh = null;
            }

            var auth = await ReadAsync<AuthResponse>(response, timeout.Token);
            s_pendingRefresh = null;
            if (sameServer)
            {
                stored!.RefreshToken = auth.RefreshToken;
                stored.RefreshTokenExpiresAt = auth.RefreshTokenExpiresAt;
                stored.SessionId = auth.SessionId;
                sessionStore.Save(stored);
            }

            return auth;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        // Wait (briefly) for a rotation in flight, so the token revoked here is
        // the current one and not one the server has already replaced.
        var entered = await RefreshGate.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        try
        {
            await RevokeRefreshTokenAsync(session.RefreshToken, cancellationToken);
        }
        finally
        {
            if (entered)
            {
                RefreshGate.Release();
            }
        }
    }

    private async Task RevokeRefreshTokenAsync(string? refreshToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return;
        }

        try
        {
            using var response = await Http.PostAsJsonAsync(
                "api/auth/logout",
                new LogoutRequest(refreshToken),
                JsonOptions,
                cancellationToken);
        }
        catch (Exception)
        {
        }
    }

    public async Task<IReadOnlyList<ChannelDto>> GetChannelsAsync(CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/channels"),
            ReadListAsync<ChannelDto>,
            cancellationToken);
    }

    public async Task<MessagePageDto> GetMessagesAsync(
        Guid channelId,
        DateTimeOffset? before = null,
        int limit = 50,
        CancellationToken cancellationToken = default,
        Guid? beforeId = null)
    {
        var path = $"api/channels/{channelId}/messages?limit={limit}";
        if (before is not null)
        {
            path += $"&before={Uri.EscapeDataString(before.Value.UtcDateTime.ToString("O"))}";

            // Tells apart messages stored in the same tick as the cursor.
            if (beforeId is { } id)
            {
                path += $"&beforeId={id:D}";
            }
        }

        return ConversationGuards.OnlyFrom(channelId, await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            ReadAsync<MessagePageDto>,
            cancellationToken));
    }

    /// <summary>The page right after a message (its send time and id), oldest first.</summary>
    public async Task<MessagePageDto> GetMessagesAfterAsync(
        Guid channelId,
        DateTimeOffset after,
        Guid afterId,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var path = $"api/channels/{channelId}/messages?limit={limit}" +
                   $"&after={Uri.EscapeDataString(after.UtcDateTime.ToString("O"))}&afterId={afterId:D}";
        return ConversationGuards.OnlyFrom(channelId, await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            ReadAsync<MessagePageDto>,
            cancellationToken));
    }

    public async Task<MessageDto> SendChannelMessageAsync(
        Guid channelId,
        QuickReplyRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/channels/{channelId}/messages")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<MessageDto>,
            cancellationToken);
    }

    public async Task<WhisperMessageDto> SendWhisperMessageAsync(
        Guid conversationId,
        QuickReplyRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/whispers/{conversationId}/messages")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<WhisperMessageDto>,
            cancellationToken);
    }

    public async Task<IReadOnlyList<DeviceKeyDto>> GetMyDeviceKeysAsync(
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/e2ee/devices"),
            ReadListAsync<DeviceKeyDto>,
            cancellationToken);
    }

    public async Task<DeviceKeyDto> RegisterDeviceKeyAsync(
        RegisterDeviceKeyRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/e2ee/devices")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<DeviceKeyDto>,
            cancellationToken);
    }

    public async Task ReplaceAccountIdentityAsync(
        ReplaceAccountIdentityRequest request,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, "api/e2ee/identity")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);
    }

    public async Task CertifyDeviceAsync(
        Guid deviceId,
        DeviceCertificateRequest request,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, $"api/e2ee/devices/{deviceId}/certificate")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);
    }

    public async Task SendIdentityTransferAsync(
        IdentityTransferRequest request,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/e2ee/identity/transfers")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);
    }

    /// <summary>The room's signed member list and its members' join proofs; null when the server has no list.</summary>
    public async Task<RoomMembershipDto?> GetRoomMembershipAsync(
        Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/e2ee/channels/{channelId}/member-list"),
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NoContent)
                {
                    return null;
                }

                return await ReadAsync<RoomMembershipDto>(response, token);
            },
            cancellationToken);
    }

    public async Task SetRoomMemberListAsync(
        Guid channelId,
        SignedMemberListDto list,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, $"api/e2ee/channels/{channelId}/member-list")
            {
                Content = JsonContent.Create(list, options: JsonOptions)
            },
            cancellationToken);
    }

    public async Task SetWhisperTimerAsync(
        Guid conversationId,
        DisappearingTimerDto timer,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, $"api/whispers/{conversationId}/timer")
            {
                Content = JsonContent.Create(timer, options: JsonOptions)
            },
            cancellationToken);
    }

    public async Task SetChannelTimerAsync(
        Guid channelId,
        DisappearingTimerDto timer,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, $"api/channels/{channelId}/timer")
            {
                Content = JsonContent.Create(timer, options: JsonOptions)
            },
            cancellationToken);
    }

    /// <summary>The newest changes of a whisper's disappearing-message timer, oldest first.</summary>
    public async Task<IReadOnlyList<DisappearingTimerChangeDto>> GetWhisperTimerChangesAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/whispers/{conversationId}/timer/changes"),
            ReadListAsync<DisappearingTimerChangeDto>,
            cancellationToken);
    }

    /// <summary>The newest changes of a room's disappearing-message timer, oldest first.</summary>
    public async Task<IReadOnlyList<DisappearingTimerChangeDto>> GetChannelTimerChangesAsync(
        Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/channels/{channelId}/timer/changes"),
            ReadListAsync<DisappearingTimerChangeDto>,
            cancellationToken);
    }

    public async Task SendDevicePairingMessageAsync(
        DevicePairingMessageRequest request,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/e2ee/pairing")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);
    }

    /// <summary>Stores a sender key's shares, one per recipient device.</summary>
    public async Task PutSenderKeyAsync(
        PutSenderKeyRequest request,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, "api/e2ee/sender-keys")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);
    }

    /// <summary>The shares of the named sender keys that are for this account's devices.</summary>
    public async Task<IReadOnlyList<SenderKeyShareResult>> QuerySenderKeysAsync(
        SenderKeyQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/e2ee/sender-keys/query")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadListAsync<SenderKeyShareResult>,
            cancellationToken);
    }

    public Task PutVaultEntriesAsync(PutVaultEntriesRequest request, CancellationToken cancellationToken = default) =>
        SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, "api/e2ee/vault/entries")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);

    /// <summary>The account's vault entries of the named sender keys.</summary>
    public Task<IReadOnlyList<VaultEntryDto>> QueryVaultEntriesAsync(VaultEntryQueryRequest request, CancellationToken cancellationToken = default) =>
        SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/e2ee/vault/entries/query")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadListAsync<VaultEntryDto>,
            cancellationToken);

    /// <summary>The vault keys sealed for one of the account's devices.</summary>
    public async Task RotateReceiveKeysAsync(Guid deviceId, RotateReceiveKeysRequest request, CancellationToken cancellationToken = default) =>
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, $"api/e2ee/devices/{deviceId:D}/receive-keys")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);

    /// <summary>The shares held for one of this account's devices, after the one with <paramref name="after"/>.</summary>
    public Task<IReadOnlyList<DeviceShareDto>> GetDeviceSharesAsync(Guid deviceId, long after, int limit, CancellationToken cancellationToken = default) =>
        SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/e2ee/devices/{deviceId:D}/shares?after={after}&limit={limit}"),
            ReadListAsync<DeviceShareDto>,
            cancellationToken);

    public async Task ReleaseDeviceSharesAsync(Guid deviceId, ReleaseSharesRequest request, CancellationToken cancellationToken = default) =>
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/e2ee/devices/{deviceId:D}/shares/release")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);

    public Task<IReadOnlyList<VaultKeyEnvelopeDto>> GetVaultKeysAsync(Guid deviceId, CancellationToken cancellationToken = default) =>
        SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/e2ee/vault/keys?deviceId={deviceId:D}"),
            ReadListAsync<VaultKeyEnvelopeDto>,
            cancellationToken);

    public Task<VaultKeyStateDto> GetVaultKeyStateAsync(CancellationToken cancellationToken = default) =>
        SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/e2ee/vault/keys/current"),
            ReadAsync<VaultKeyStateDto>,
            cancellationToken);

    public Task PutVaultKeyAsync(PutVaultKeyRequest request, CancellationToken cancellationToken = default) =>
        SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Put, "api/e2ee/vault/keys")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);

    /// <summary>The account's recovery envelope, or null if there is none.</summary>
    public Task<RecoveryEnvelopeDto?> GetRecoveryEnvelopeAsync(CancellationToken cancellationToken = default) =>
        SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/e2ee/vault/recovery"),
            async (response, token) => response.StatusCode == HttpStatusCode.NoContent
                ? null
                : await ReadAsync<RecoveryEnvelopeDto>(response, token),
            cancellationToken);

    /// <summary>The account's vault record of <paramref name="kind"/>, or null if there is none.</summary>
    public Task<VaultRecordDto?> GetVaultRecordAsync(string kind, CancellationToken cancellationToken = default) =>
        SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/e2ee/vault/records/{Uri.EscapeDataString(kind)}"),
            async (response, token) => response.StatusCode == HttpStatusCode.NoContent
                ? null
                : await ReadAsync<VaultRecordDto>(response, token),
            cancellationToken);

    /// <summary>
    /// Stores the next revision of a vault record. Throws <see cref="ApiException"/>
    /// with <c>vault_record_outdated</c> when another device wrote it meanwhile.
    /// </summary>
    public Task<VaultRecordDto> PutVaultRecordAsync(string kind, PutVaultRecordRequest request, CancellationToken cancellationToken = default) =>
        SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Put, $"api/e2ee/vault/records/{Uri.EscapeDataString(kind)}")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<VaultRecordDto>,
            cancellationToken);

    /// <summary>Throws <see cref="ApiException"/> (<c>current_password_invalid</c>) unless the password is right.</summary>
    public Task CheckPasswordAsync(string currentPassword, CancellationToken cancellationToken = default) =>
        SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/account/password-check")
            {
                Content = JsonContent.Create(new PasswordCheckRequest(currentPassword), options: JsonOptions)
            },
            cancellationToken);

    public async Task<IReadOnlyList<DevicePairingMessageDto>> TakeDevicePairingMessagesAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/e2ee/pairing?deviceId={deviceId}"),
            ReadListAsync<DevicePairingMessageDto>,
            cancellationToken);
    }

    public async Task<IReadOnlyList<IdentityTransferDto>> TakeIdentityTransfersAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/e2ee/identity/transfers?deviceId={deviceId}"),
            ReadListAsync<IdentityTransferDto>,
            cancellationToken);
    }

    public async Task<ScreenShareInfoDto> StartScreenShareAsync(
        Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/screenshare/{channelId}/start"),
            ReadAsync<ScreenShareInfoDto>,
            cancellationToken);
    }

    public async Task StopScreenShareAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/screenshare/{channelId}"),
            cancellationToken);
    }

    public async Task<ScreenShareInfoDto?> GetScreenShareInfoAsync(
        Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/screenshare/{channelId}"),
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NoContent)
                {
                    return null;
                }

                return await ReadAsync<ScreenShareInfoDto>(response, token);
            },
            cancellationToken);
    }

    public async Task<ScreenShareInfoDto> UploadScreenShareFrameAsync(
        Guid channelId,
        byte[] frame,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/screenshare/{channelId}/frame")
            {
                Content = new ByteArrayContent(frame)
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("image/jpeg") }
                }
            },
            ReadAsync<ScreenShareInfoDto>,
            cancellationToken);
    }

    /// <summary>
    /// Fetches the current screen frame. With <paramref name="knownETag"/> the
    /// server answers 304 when the frame has not changed (older servers ignore
    /// it and always send the frame).
    /// </summary>
    public async Task<ScreenShareFrameResult> GetScreenShareFrameAsync(
        Guid channelId,
        string? knownETag = null,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, $"api/screenshare/{channelId}/frame");
                if (!string.IsNullOrEmpty(knownETag) &&
                    EntityTagHeaderValue.TryParse(knownETag, out var tag))
                {
                    request.Headers.IfNoneMatch.Add(tag);
                }

                return request;
            },
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NoContent)
                {
                    return ScreenShareFrameResult.Ended;
                }

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return ScreenShareFrameResult.Unchanged;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw await CreateApiExceptionAsync(response, token);
                }

                var bytes = await ResponseLimits.ReadBytesAsync(response, ResponseLimits.MaxScreenFrameBytes, token);
                return new ScreenShareFrameResult(bytes, response.Headers.ETag?.ToString(), false);
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<ChannelDeviceKeyDto>> GetChannelDeviceKeysAsync(
        Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/e2ee/channels/{channelId}"),
            ReadListAsync<ChannelDeviceKeyDto>,
            cancellationToken);
    }

    public async Task<IReadOnlyList<DeviceKeyDto>> GetUserDeviceKeysAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/e2ee/users/{userId}"),
            ReadListAsync<DeviceKeyDto>,
            cancellationToken);
    }

    /// <summary>The account's devices and sign-ins, this one first.</summary>
    public async Task<IReadOnlyList<AccountDeviceDto>> GetAccountDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/account/devices"),
            ReadListAsync<AccountDeviceDto>,
            cancellationToken);
    }

    /// <summary>
    /// Removes a device (its keys and every sign-in on it) or a sign-in from
    /// the account; it is signed out at once.
    /// </summary>
    public async Task RemoveAccountDeviceAsync(
        RemoveAccountDeviceRequest request,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/account/devices/remove")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);
    }

    /// <summary>The account's security notices that no device has handled yet, newest first.</summary>
    public async Task<IReadOnlyList<SecurityNoticeDto>> GetSecurityNoticesAsync(
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/account/notices"),
            ReadListAsync<SecurityNoticeDto>,
            cancellationToken);
    }

    /// <summary>Marks a security notice handled on every device of the account.</summary>
    public async Task HandleSecurityNoticeAsync(long noticeId, CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/account/notices/{noticeId}"),
            cancellationToken);
    }

    public async Task<IReadOnlyList<PasskeySummaryDto>> GetPasskeysAsync(
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/me/passkeys"),
            ReadListAsync<PasskeySummaryDto>,
            cancellationToken);
    }

    /// <summary>Removes an own upload that was not sent (frees the server's pending-upload budget).</summary>
    public async Task DiscardAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/attachments/{attachmentId}"),
            cancellationToken);
    }

    public async Task DeletePasskeyAsync(Guid passkeyId, CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/me/passkeys/{passkeyId}"),
            cancellationToken);
    }

    public async Task<PasskeyCeremonyDto> BeginPasskeyRegistrationAsync(
        string nickname,
        string currentPassword,
        string? totpCode,
        CancellationToken cancellationToken = default)
    {
        var request = new PasskeyRegisterBeginRequest(nickname, currentPassword, totpCode);
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/me/passkeys/register/begin")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<PasskeyCeremonyDto>,
            cancellationToken);
    }

    public async Task<PasskeyCeremonyDto> BeginPasskeyLoginAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        using var response = await Http.PostAsJsonAsync(
            "api/passkeys/login/begin",
            new PasskeyLoginBeginRequest(username),
            JsonOptions,
            cancellationToken);
        return await ReadAsync<PasskeyCeremonyDto>(response, cancellationToken);
    }

    public async Task<PasskeyStatusDto?> GetPasskeyRegistrationStatusAsync(
        Guid ceremonyId,
        string pollSecret,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(
                HttpMethod.Get,
                $"api/me/passkeys/register/status?ceremonyId={ceremonyId}&pollSecret={Uri.EscapeDataString(pollSecret)}"),
            ReadPasskeyStatusAsync,
            cancellationToken);
    }

    public async Task<PasskeyStatusDto?> GetPasskeyLoginStatusAsync(
        Guid ceremonyId,
        string pollSecret,
        CancellationToken cancellationToken = default)
    {
        using var response = await Http.GetAsync(
            $"api/passkeys/login/status?ceremonyId={ceremonyId}&pollSecret={Uri.EscapeDataString(pollSecret)}",
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadAsync<PasskeyStatusDto>(response, cancellationToken);
    }

    /// <summary>
    /// Finishes a passkey sign-in with the code the browser showed after the
    /// passkey was verified (status <c>confirm</c>).
    /// </summary>
    public async Task<AuthResponse> ClaimPasskeyLoginAsync(
        Guid ceremonyId,
        string pollSecret,
        string code,
        CancellationToken cancellationToken = default)
    {
        using var response = await Http.PostAsJsonAsync(
            $"api/passkeys/login/{ceremonyId}/claim",
            new PasskeyLoginClaimRequest(pollSecret, code),
            JsonOptions,
            cancellationToken);
        return await ReadAsync<AuthResponse>(response, cancellationToken);
    }

    private static async Task<PasskeyStatusDto?> ReadPasskeyStatusAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadAsync<PasskeyStatusDto>(response, cancellationToken);
    }

    public async Task<IReadOnlyList<MessageDto>> SearchChannelMessagesAsync(
        Guid channelId,
        string query,
        int limit = 30,
        CancellationToken cancellationToken = default)
    {
        return ConversationGuards.OnlyFrom(channelId, await SendAuthorizedAsync(
            () => new HttpRequestMessage(
                HttpMethod.Get,
                $"api/channels/{channelId}/messages/search?q={Uri.EscapeDataString(query)}&limit={limit}"),
            ReadListAsync<MessageDto>,
            cancellationToken));
    }

    public async Task<AttachmentDto> UploadAttachmentAsync(
        string filePath,
        string? fileName = null,
        string? contentType = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        fileName = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(filePath) : fileName;
        contentType = string.IsNullOrWhiteSpace(contentType) ? GuessContentType(fileName) : contentType;

        // Given up when nothing moved for a while (a stalled connection, or a
        // server that does not answer once it has the file), not when the
        // transfer as a whole takes long.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(UploadIdleTimeout);
        var watchedProgress = new IdleResettingProgress(idle, UploadIdleTimeout, progress);

        return await SendAuthorizedAsync(
            () =>
            {
                var content = new MultipartFormDataContent();
                var stream = File.OpenRead(filePath);
                var progressStream = new ProgressReadStream(stream, stream.Length, watchedProgress);
                var fileContent = new StreamContent(progressStream);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                content.Add(fileContent, "file", fileName);
                var request = new HttpRequestMessage(HttpMethod.Post, "api/attachments")
                {
                    Content = content
                };

                // The server checks the upload quota before it reads the body;
                // with this it answers before the file is sent. (If it does
                // not answer within a second, the file is sent anyway.)
                request.Headers.ExpectContinue = true;
                return request;
            },
            ReadAsync<AttachmentDto>,
            idle.Token,
            UploadHttp);
    }

    public async Task DownloadAttachmentAsync(
        Guid attachmentId,
        string targetPath,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAuthorizedAsync(
                () => new HttpRequestMessage(HttpMethod.Get, $"api/attachments/{attachmentId}"),
                async (response, token) =>
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        throw await CreateApiExceptionAsync(response, token);
                    }

                    // A stalled transfer is given up after a minute without
                    // data, not after a fixed time for the whole file.
                    var maxBytes = session.ServerInfo?.Limits?.MaxAttachmentBytes ?? ResponseLimits.MaxAttachmentBytes;
                    await using var source = await ResponseLimits.OpenAsync(response, maxBytes, token);
                    await using var target = new FileStream(targetPath, PrivateCreateOptions());
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await source.ReadAsync(buffer, token)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), token);
                        hash.AppendData(buffer, 0, read);
                    }

                    if (!string.IsNullOrWhiteSpace(expectedSha256))
                    {
                        var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
                        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ApiException(
                                500,
                                "attachment_integrity",
                                "The downloaded attachment failed its SHA-256 check.");
                        }
                    }

                    return true;
                },
                cancellationToken);
        }
        catch
        {
            try
            {
                if (File.Exists(targetPath))
                {
                    File.Delete(targetPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }

    private static string GuessContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".txt" or ".log" or ".md" => "text/plain",
        ".json" => "application/json",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".7z" => "application/x-7z-compressed",
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        _ => "application/octet-stream"
    };

    public async Task<IReadOnlyList<ChannelMemberDto>> GetChannelMembersAsync(
        Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/channels/{channelId}/members"),
            ReadListAsync<ChannelMemberDto>,
            cancellationToken);
    }

    public async Task AddChannelMemberAsync(
        Guid channelId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/channels/{channelId}/members/{userId}"),
            cancellationToken);
    }

    public async Task RemoveChannelMemberAsync(
        Guid channelId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/channels/{channelId}/members/{userId}"),
            cancellationToken);
    }

    public async Task RotateRoomCodeAsync(
        Guid channelId,
        RotateRoomCodeRequest request,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/channels/{channelId}/rotate-code")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            cancellationToken);
    }

    public async Task DeletePrivateRoomAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/channels/{channelId}"),
            cancellationToken);
    }

    public async Task<ChannelDto> CreatePrivateRoomAsync(
        PrivateRoomCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/channels/private")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<ChannelDto>,
            cancellationToken);
    }

    public async Task<ChannelDto> JoinPrivateRoomAsync(
        JoinPrivateRoomRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/channels/private/join")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<ChannelDto>,
            cancellationToken);
    }

    public async Task<IReadOnlyList<WhisperConversationDto>> GetWhispersAsync(
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/whispers"),
            ReadListAsync<WhisperConversationDto>,
            cancellationToken);
    }

    public async Task<WhisperConversationDto> GetOrCreateWhisperAsync(
        Guid otherUserId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/whispers/{otherUserId}")
            {
                Content = JsonContent.Create(new { }, options: JsonOptions)
            },
            ReadAsync<WhisperConversationDto>,
            cancellationToken);
    }

    public async Task<WhisperPageDto> GetWhisperMessagesAsync(
        Guid conversationId,
        DateTimeOffset? before = null,
        int limit = 50,
        CancellationToken cancellationToken = default,
        Guid? beforeId = null)
    {
        var path = $"api/whispers/{conversationId}/messages?limit={limit}";
        if (before is not null)
        {
            path += $"&before={Uri.EscapeDataString(before.Value.UtcDateTime.ToString("O"))}";

            // Tells apart messages stored in the same tick as the cursor.
            if (beforeId is { } id)
            {
                path += $"&beforeId={id:D}";
            }
        }

        return ConversationGuards.OnlyFrom(conversationId, await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            ReadAsync<WhisperPageDto>,
            cancellationToken));
    }

    /// <summary>The whisper page right after a message, oldest first; see <see cref="GetMessagesAfterAsync"/>.</summary>
    public async Task<WhisperPageDto> GetWhisperMessagesAfterAsync(
        Guid conversationId,
        DateTimeOffset after,
        Guid afterId,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var path = $"api/whispers/{conversationId}/messages?limit={limit}" +
                   $"&after={Uri.EscapeDataString(after.UtcDateTime.ToString("O"))}&afterId={afterId:D}";
        return ConversationGuards.OnlyFrom(conversationId, await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            ReadAsync<WhisperPageDto>,
            cancellationToken));
    }

    public async Task<IReadOnlyList<ContactDto>> GetContactsAsync(
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/contacts"),
            ReadListAsync<ContactDto>,
            cancellationToken);
    }

    public async Task<ContactDto> AddContactAsync(
        Guid contactId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Put, $"api/contacts/{contactId}"),
            ReadAsync<ContactDto>,
            cancellationToken);
    }

    public async Task RemoveContactAsync(Guid contactId, CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/contacts/{contactId}"),
            cancellationToken);
    }

    public async Task<AdminUserDto> SetUserRoleAsync(
        Guid userId,
        string role,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Patch, $"api/admin/users/{userId}/role")
            {
                Content = JsonContent.Create(new SetRoleRequest(role), options: JsonOptions)
            },
            ReadAsync<AdminUserDto>,
            cancellationToken);
    }

    public async Task<AdminUserDto> MuteUserAsync(
        Guid userId,
        int durationMinutes,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/moderation/users/{userId}/mute")
            {
                Content = JsonContent.Create(
                    new ModerationActionRequest(reason, durationMinutes),
                    options: JsonOptions)
            },
            ReadAsync<AdminUserDto>,
            cancellationToken);
    }

    public async Task<AdminUserDto> UnmuteUserAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/moderation/users/{userId}/mute"),
            ReadAsync<AdminUserDto>,
            cancellationToken);
    }

    public async Task KickUserAsync(
        Guid userId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/moderation/users/{userId}/kick")
            {
                Content = JsonContent.Create(new ModerationActionRequest(reason), options: JsonOptions)
            },
            cancellationToken);
    }

    public async Task<string> ResetUserPasswordAsync(
        Guid userId,
        bool resetTwoFactor,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/admin/users/{userId}/password-reset")
            {
                Content = JsonContent.Create(new ResetPasswordRequest(resetTwoFactor), options: JsonOptions)
            },
            ReadAsync<ResetPasswordResponse>,
            cancellationToken);
        return response.TemporaryPassword;
    }

    public async Task<AdminUserDto> BanUserAsync(
        Guid userId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/admin/users/{userId}/ban")
            {
                Content = JsonContent.Create(new ModerationActionRequest(reason), options: JsonOptions)
            },
            ReadAsync<AdminUserDto>,
            cancellationToken);
    }

    public async Task<AdminUserDto> UnbanUserAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/admin/users/{userId}/ban"),
            ReadAsync<AdminUserDto>,
            cancellationToken);
    }

    public async Task<UserDto> GetMeAsync(CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/me"),
            ReadAsync<UserDto>,
            cancellationToken);
    }

    public async Task<TwoFactorSetupDto> SetupTwoFactorAsync(
        string password,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/me/2fa/setup")
            {
                Content = JsonContent.Create(new TwoFactorSetupRequest(password), options: JsonOptions)
            },
            ReadAsync<TwoFactorSetupDto>,
            cancellationToken);
    }

    public async Task<EnableTwoFactorResponse> EnableTwoFactorAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/me/2fa/enable")
            {
                Content = JsonContent.Create(new EnableTwoFactorRequest(code), options: JsonOptions)
            },
            ReadAsync<EnableTwoFactorResponse>,
            cancellationToken);
    }

    /// <summary>Changes the password; every other session is signed out.</summary>
    public Task ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default) =>
        ResetSessionsAsync(
            "api/me/password",
            new ChangePasswordRequest(currentPassword, newPassword),
            cancellationToken);

    /// <summary>Signs out every other session of the account.</summary>
    public Task SignOutOtherSessionsAsync(
        string currentPassword,
        CancellationToken cancellationToken = default) =>
        ResetSessionsAsync(
            "api/me/sessions/revoke",
            new SignOutOtherSessionsRequest(currentPassword),
            cancellationToken);

    /// <summary>
    /// Both calls end every other session of the account and revoke every
    /// refresh token, this client's too: it keeps its session with fresh
    /// tokens. No refresh may run with the old token while the request is
    /// in flight, so the refresh lock is held until the new tokens are
    /// stored; the access token is made fresh before taking it.
    /// </summary>
    private async Task ResetSessionsAsync<TRequest>(
        string path,
        TRequest body,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(await GetValidAccessTokenAsync(cancellationToken)))
        {
            throw new ApiException(401, "session_expired", "Session expired.");
        }

        await RefreshGate.WaitAsync(cancellationToken);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = JsonContent.Create(body, options: JsonOptions)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

            // Once the server has reset the sessions the old tokens are dead;
            // do not let the caller's token abandon the response half-way.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await Http.SendAsync(request, timeout.Token);
            var auth = await ReadAsync<AuthResponse>(response, timeout.Token);
            session.UpdateAuth(auth);
            if (session.PersistAcrossRestarts)
            {
                sessionStore.Save(session.CreatePersistedSession());
            }
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    public async Task DisableTwoFactorAsync(
        string password,
        string code,
        CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/me/2fa/disable")
            {
                Content = JsonContent.Create(new DisableTwoFactorRequest(password, code), options: JsonOptions)
            },
            cancellationToken);
    }

    public async Task<UserDto> UpdateProfileAsync(
        UpdateProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Patch, "api/me")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<UserDto>,
            cancellationToken);
    }

    public async Task<IReadOnlyList<ModerationLogDto>> GetModerationLogAsync(
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"api/admin/moderation-log?limit={limit}"),
            ReadListAsync<ModerationLogDto>,
            cancellationToken);
    }

    public async Task<IReadOnlyList<AdminUserDto>> GetAdminUsersAsync(CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/moderation/users"),
            ReadListAsync<AdminUserDto>,
            cancellationToken);
    }

    public async Task<IReadOnlyList<InviteDto>> GetInvitesAsync(CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/admin/invites"),
            ReadListAsync<InviteDto>,
            cancellationToken);
    }

    public async Task<InviteDto> CreateInviteAsync(
        CreateInviteRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/admin/invites")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<InviteDto>,
            cancellationToken);
    }

    public async Task<InviteDto> RevokeInviteAsync(Guid inviteId, CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/admin/invites/{inviteId}"),
            ReadAsync<InviteDto>,
            cancellationToken);
    }

    public async Task<ChannelDto> CreateChannelAsync(
        CreateChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/admin/channels")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<ChannelDto>,
            cancellationToken);
    }

    public async Task<ChannelDto> UpdateChannelAsync(
        Guid channelId,
        UpdateChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Patch, $"api/admin/channels/{channelId}")
            {
                Content = JsonContent.Create(request, options: JsonOptions)
            },
            ReadAsync<ChannelDto>,
            cancellationToken);
    }

    public async Task DeleteChannelAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        await SendAuthorizedVoidAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"api/admin/channels/{channelId}"),
            cancellationToken);
    }

    public async Task<AttachmentKeyRotationDto> RotateAttachmentKeyAsync(
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/admin/attachments/rotate-key"),
            ReadAsync<AttachmentKeyRotationDto>,
            cancellationToken);
    }

    public async Task<IReadOnlyList<DatabaseBackupDto>> GetDatabaseBackupsAsync(
        CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/admin/backups"),
            ReadListAsync<DatabaseBackupDto>,
            cancellationToken);
    }

    public async Task<DatabaseBackupDto> CreateDatabaseBackupAsync(CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "api/admin/backups"),
            ReadAsync<DatabaseBackupDto>,
            cancellationToken);
    }

    /// <summary>What goes wrong on the server, for administrators.</summary>
    public async Task<ServerStatusDto> GetServerStatusAsync(CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/admin/status"),
            ReadAsync<ServerStatusDto>,
            cancellationToken);
    }

    public async Task<ServerStatsDto> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        return await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "api/moderation/stats"),
            ReadAsync<ServerStatsDto>,
            cancellationToken);
    }

    public async Task<string?> GetValidAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (session.IsAuthenticated &&
            !string.IsNullOrWhiteSpace(session.AccessToken) &&
            session.AccessTokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60))
        {
            return session.AccessToken;
        }

        var outcome = await TryRefreshAsync(force: false, cancellationToken);
        if (outcome == RefreshOutcome.Success)
        {
            return session.AccessToken;
        }

        if (outcome == RefreshOutcome.AuthFailure)
        {
            await ExpireSessionAsync();
            return null;
        }

        // A transient network/server problem must not destroy the local session.
        // Return the current (possibly expired) token so reconnects keep trying.
        return session.AccessToken;
    }

    /// <summary>
    /// The server refused the current access token although it has not
    /// expired: its session may have ended (removed from the device list,
    /// signed out elsewhere). A forced refresh tells. False when the session
    /// has ended; it is then expired as after any refused refresh, and the
    /// app goes back to the sign-in.
    /// </summary>
    public async Task<bool> RefreshAfterRejectionAsync(CancellationToken cancellationToken = default)
    {
        if (await TryRefreshAsync(force: true, cancellationToken) == RefreshOutcome.AuthFailure)
        {
            await ExpireSessionAsync();
            return false;
        }

        return true;
    }

    public void Reset()
    {
        _uploadHttp?.Dispose();
        _uploadHttp = null;
        _http?.Dispose();
        _http = null;
        _baseUri = null;
    }

    /// <summary>
    /// Downloads usually land in the shared temp directory first and are
    /// decrypted in place for E2EE attachments, so create them readable by
    /// the current user only (the default umask would make them 0644).
    /// </summary>
    private static FileStreamOptions PrivateCreateOptions()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    private async Task<RefreshOutcome> TryRefreshAsync(
        bool force,
        CancellationToken cancellationToken)
    {
        await RefreshGate.WaitAsync(cancellationToken);
        try
        {
            if (!session.IsAuthenticated || string.IsNullOrWhiteSpace(session.RefreshToken))
            {
                return RefreshOutcome.AuthFailure;
            }

            if (!force && session.AccessTokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60))
            {
                return RefreshOutcome.Success;
            }

            // A notification reply (its own client) may have rotated the
            // stored token since; presenting the spent one in memory would
            // count as reuse and end every session of the account.
            if (session.PersistAcrossRestarts &&
                sessionStore.Load() is { } stored &&
                stored.IsNewerThan(
                    session.RefreshToken,
                    session.RefreshTokenExpiresAt,
                    session.ServerUri,
                    session.User?.Username,
                    session.SessionId))
            {
                session.AdoptRefreshToken(stored.RefreshToken, stored.RefreshTokenExpiresAt);
            }

            var generation = session.Generation;

            // Refresh tokens rotate: once the server has accepted this request
            // the old token is spent, and presenting it again counts as reuse
            // and revokes every session of the account. So the caller's token
            // (cancelled e.g. on every room switch) must not abort the request
            // half-way; only a timeout of its own does.
            using var refreshTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var refreshToken = session.RefreshToken!;
            using var response = await Http.PostAsJsonAsync(
                "api/auth/refresh",
                new RefreshRequest(refreshToken, AttemptIdFor(refreshToken)),
                JsonOptions,
                refreshTimeout.Token);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // Only the server itself can declare the token dead, and it
                // does so with one of its error codes. A bare 401 or 403
                // comes from something in between (a proxy with an allow
                // list, a VPN gateway, a firewall) and says nothing about
                // the session: taken as its end, leaving the VPN signed the
                // user out and deleted the stored sign-in.
                var refused = await CreateApiExceptionAsync(response, refreshTimeout.Token);
                if (!IsSessionEndingCode(refused.Code))
                {
                    return RefreshOutcome.Transient;
                }

                // The session this refresh belonged to is gone already
                // (signed out, signed in again): the answer must not end
                // the one that replaced it.
                if (session.Generation != generation)
                {
                    return RefreshOutcome.Transient;
                }

                s_pendingRefresh = null;
                return RefreshOutcome.AuthFailure;
            }

            if (!response.IsSuccessStatusCode)
            {
                return RefreshOutcome.Transient;
            }

            var auth = await ReadAsync<AuthResponse>(response, refreshTimeout.Token);
            s_pendingRefresh = null;
            if (!session.TryUpdateAuth(auth, generation))
            {
                // Signed out (or into another account) while this refresh was
                // in flight: the new session must not outlive the sign-out.
                // Not an auth failure of the current session, if there is one.
                await RevokeRefreshTokenAsync(auth.RefreshToken, CancellationToken.None);
                return RefreshOutcome.Transient;
            }

            if (session.PersistAcrossRestarts)
            {
                sessionStore.Save(session.CreatePersistedSession());
            }

            return RefreshOutcome.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return RefreshOutcome.Transient;
        }
        catch (Exception)
        {
            return RefreshOutcome.Transient;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    /// <summary>The server's answers that mean "this sign-in is over".</summary>
    internal static bool IsSessionEndingCode(string? code) =>
        code is "invalid_refresh_token" or "account_banned";

    private async Task ExpireSessionAsync()
    {
        if (!session.IsAuthenticated)
        {
            return;
        }

        session.Clear();
        sessionStore.Clear();
        session.NotifyExpired();
        await Task.CompletedTask;
    }

    private async Task<T> SendAuthorizedAsync<T>(
        Func<HttpRequestMessage> requestFactory,
        Func<HttpResponseMessage, CancellationToken, Task<T>> reader,
        CancellationToken cancellationToken,
        HttpClient? client = null)
    {
        client ??= Http;
        var token = await GetValidAccessTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ApiException(401, "session_expired", "Session expired.");
        }

        using var request = requestFactory();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            var outcome = await TryRefreshAsync(force: true, cancellationToken);
            if (outcome == RefreshOutcome.Success)
            {
                var refreshedToken = session.AccessToken;
                if (!string.IsNullOrWhiteSpace(refreshedToken))
                {
                    using var retryRequest = requestFactory();
                    retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);
                    using var retryResponse = await client.SendAsync(
                        retryRequest,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken);
                    return await reader(retryResponse, cancellationToken);
                }
            }
            else if (outcome == RefreshOutcome.AuthFailure)
            {
                await ExpireSessionAsync();
                throw new ApiException(401, "session_expired", "Session expired.");
            }
        }

        return await reader(response, cancellationToken);
    }

    private static async Task<IReadOnlyList<T>> ReadListAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        await using var stream = await ResponseLimits.OpenAsync(response, ResponseLimits.MaxJsonBytes, cancellationToken);
        var items = await JsonSerializer.DeserializeAsync<List<T>>(stream, JsonOptions, cancellationToken);
        return items ?? [];
    }

    private static async Task<T> ReadAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        await using var stream = await ResponseLimits.OpenAsync(response, ResponseLimits.MaxJsonBytes, cancellationToken);
        var result = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
        return result ?? throw new ApiException(
            (int)response.StatusCode,
            "invalid_response",
            "The server returned an empty response.");
    }

    private async Task SendAuthorizedVoidAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        var token = await GetValidAccessTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ApiException(401, "session_expired", "Session expired.");
        }

        using var request = requestFactory();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            var outcome = await TryRefreshAsync(force: true, cancellationToken);
            if (outcome == RefreshOutcome.Success)
            {
                var refreshedToken = session.AccessToken;
                if (!string.IsNullOrWhiteSpace(refreshedToken))
                {
                    using var retryRequest = requestFactory();
                    retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);
                    using var retryResponse = await Http.SendAsync(
                        retryRequest,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken);
                    if (!retryResponse.IsSuccessStatusCode)
                    {
                        throw await CreateApiExceptionAsync(retryResponse, cancellationToken);
                    }

                    return;
                }
            }
            else if (outcome == RefreshOutcome.AuthFailure)
            {
                await ExpireSessionAsync();
                throw new ApiException(401, "session_expired", "Session expired.");
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }
    }

    private static async Task<ApiException> CreateApiExceptionAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var code = status switch
        {
            401 => "unauthorized",
            403 => "forbidden",
            404 => "not_found",
            429 => "rate_limited",
            >= 300 and < 400 => "redirected",
            _ when status >= 500 => "internal_error",
            _ => "request_failed"
        };
        var detail = response.ReasonPhrase ?? "Request failed.";

        try
        {
            // Best effort: a large or silent error body only costs its detail.
            await using var stream = await ResponseLimits.OpenAsync(
                response,
                ResponseLimits.MaxErrorBytes,
                cancellationToken,
                TimeSpan.FromSeconds(10));
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (document.RootElement.TryGetProperty("code", out var codeElement) &&
                    codeElement.ValueKind == JsonValueKind.String)
                {
                    code = codeElement.GetString() ?? code;
                }

                if (document.RootElement.TryGetProperty("detail", out var detailElement) &&
                    detailElement.ValueKind == JsonValueKind.String)
                {
                    detail = detailElement.GetString() ?? detail;
                }
            }
        }
        catch (Exception)
        {
        }

        return new ApiException(status, code, detail);
    }

    private HttpClient Http => _http ?? throw new InvalidOperationException("API client is not configured.");

    private HttpClient UploadHttp => _uploadHttp ?? throw new InvalidOperationException("API client is not configured.");

    /// <summary>
    /// Forwards upload progress and pushes the idle deadline back each time
    /// data was handed to the connection.
    /// </summary>
    private sealed class IdleResettingProgress(
        CancellationTokenSource idle,
        TimeSpan timeout,
        IProgress<double>? inner) : IProgress<double>
    {
        public void Report(double value)
        {
            try
            {
                idle.CancelAfter(timeout);
            }
            catch (ObjectDisposedException)
            {
                // The request already finished.
            }

            inner?.Report(value);
        }
    }

    private enum RefreshOutcome
    {
        Success,
        AuthFailure,
        Transient
    }

    private sealed class ProgressReadStream(
        Stream inner,
        long length,
        IProgress<double>? progress) : Stream
    {
        private long _read;
        private bool _completed;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Report(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            Report(read);
            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void Report(int read)
        {
            _read += read;
            if (progress is null)
            {
                return;
            }

            if (_read >= length && !_completed)
            {
                _completed = true;
                progress.Report(1);
                return;
            }

            progress.Report(length <= 0 ? 1 : (double)_read / length);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>Result of a screen frame poll.</summary>
public sealed record ScreenShareFrameResult(byte[]? Bytes, string? ETag, bool HasEnded)
{
    public static ScreenShareFrameResult Ended { get; } = new(null, null, true);
    public static ScreenShareFrameResult Unchanged { get; } = new(null, null, false);
}
