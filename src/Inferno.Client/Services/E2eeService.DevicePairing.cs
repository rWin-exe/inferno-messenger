using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Inferno.Client.Localization;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

public enum DevicePairingStage
{
    None,

    /// <summary>Waiting for the other device's part.</summary>
    Waiting,

    /// <summary>Both screens show the code; the owner says whether they are the same.</summary>
    Compare,

    /// <summary>This device shows its QR code for the other one to scan.</summary>
    ShowQr,

    Done,

    Failed
}

/// <summary>What the comparison of two devices shows right now.</summary>
public sealed record DevicePairingState(
    DevicePairingStage Stage,
    bool IsHolder = false,
    string? OtherDeviceName = null,
    string? Code = null,
    string? QrText = null,
    string? Message = null)
{
    public static DevicePairingState None { get; } = new(DevicePairingStage.None);
}

/// <summary>
/// Confirming a new device of the account, on both of its ends: the device
/// that holds the account identity and the one that waits for it. The
/// identity is handed over only after the owner compared the two devices,
/// by a code both screens show or by scanning the new device's QR code (see
/// <see cref="DevicePairingCrypto"/>). The server only passes messages on.
/// </summary>
public sealed partial class E2eeService
{
    private const string ServerNamesOtherKeysText =
        "Der Server nennt für dieses Gerät andere Schlüssel, als das Gerät selbst zeigt. Es wurde nicht bestätigt. Melde dich auf dem neuen Gerät noch einmal an; bleibt es dabei, ändere dein Passwort.";

    internal static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(10);
    private const int MaxHeldTransfers = 8;

    private static readonly JsonSerializerOptions PairingJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SemaphoreSlim _pairingGate = new(1, 1);
    private readonly List<IdentityTransferDto> _heldTransfers = [];
    private volatile PairingSession? _pairing;
    private volatile byte[]? _pairingQrSecret;

    /// <summary>What the comparison shows; <see cref="DevicePairingState.None"/> while there is none.</summary>
    public DevicePairingState Pairing { get; private set; } = DevicePairingState.None;

    /// <summary>Raised (on any thread) when <see cref="Pairing"/> changed.</summary>
    public event Action? DevicePairingChanged;

    /// <summary>The time a comparison is measured against; tests replace it.</summary>
    internal Func<DateTimeOffset> PairingClock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// On the device that holds the identity: starts the comparison with a
    /// device that waits for confirmation. Both screens then show a code.
    /// </summary>
    public async Task StartDevicePairingAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        var (identity, _, _) = RequireHeldIdentity();
        await _pairingGate.WaitAsync(cancellationToken);
        try
        {
            var target = await FindOwnDeviceAsync(deviceId, cancellationToken);
            var sessionId = Guid.NewGuid();
            var random = DevicePairingCrypto.NewRandom();
            var pairing = new PairingSession(
                sessionId,
                IsHolder: true,
                target.DeviceId,
                target.Name,
                target.PublicKey,
                target.SigningPublicKey,
                target.KemPublicKey,
                identity.AccountIdentityPublicKey!,
                DevicePairingCrypto.Commit(random, sessionId, identity.DeviceId),
                PairingClock())
            {
                HolderRandom = random
            };
            _pairing = pairing;
            SetPairing(new DevicePairingState(DevicePairingStage.Waiting, true, target.Name));
            try
            {
                await SendPairingAsync(identity.DeviceId, target.DeviceId, new PairingMessage("start", sessionId, Commit: pairing.Commit), cancellationToken);
            }
            catch
            {
                _pairing = null;
                SetPairing(DevicePairingState.None);
                throw;
            }
        }
        finally
        {
            _pairingGate.Release();
        }
    }

    /// <summary>Fetches and handles what the other device sent for a comparison.</summary>
    public async Task ProcessDevicePairingMessagesAsync(CancellationToken cancellationToken = default)
    {
        if (_identity is not { } identity || session.User?.Id is not { } self)
        {
            return;
        }

        await _pairingGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var message in await api.TakeDevicePairingMessagesAsync(identity.DeviceId, cancellationToken))
            {
                if (ParsePairingMessage(message.Payload) is not { } parsed)
                {
                    continue;
                }

                switch (parsed.Type)
                {
                    case "start":
                        await OnPairingStartAsync(identity, message.FromDeviceId, parsed, cancellationToken);
                        break;
                    case "reply":
                        await OnPairingReplyAsync(self, identity, message.FromDeviceId, parsed, cancellationToken);
                        break;
                    case "reveal":
                        OnPairingReveal(self, identity, message.FromDeviceId, parsed);
                        break;
                    case "cancel":
                        OnPairingCancel(message.FromDeviceId, parsed);
                        break;
                }
            }
        }
        finally
        {
            _pairingGate.Release();
        }
    }

    /// <summary>
    /// The owner says both screens show the same code. The holder then
    /// certifies the new device and hands the identity over; the new device
    /// then takes it from the device it compared with, and from no other.
    /// </summary>
    public async Task ConfirmDevicePairingAsync(CancellationToken cancellationToken = default)
    {
        PairingSession pairing;
        await _pairingGate.WaitAsync(cancellationToken);
        try
        {
            if (_pairing is not { Code: not null } current || Pairing.Stage != DevicePairingStage.Compare)
            {
                return;
            }

            pairing = current;
            if (PairingClock() - pairing.StartedAt > PairingLifetime)
            {
                _pairing = null;
                SetPairing(new DevicePairingState(
                    DevicePairingStage.Failed,
                    pairing.IsHolder,
                    pairing.OtherName,
                    Message: AppLocalization.Translate("Der Abgleich ist abgelaufen. Starte ihn auf dem Gerät, das schon bestätigt ist, noch einmal.")));
                return;
            }

            if (pairing.IsHolder)
            {
                var (identity, self, identityKey) = RequireHeldIdentity();
                await CertifyAndHandOverAsync(
                    self,
                    identity,
                    identityKey,
                    pairing.OtherDeviceId,
                    pairing.OtherPublicKey,
                    pairing.OtherSigningPublicKey,
                    pairing.OtherKemPublicKey,
                    proof: null,
                    cancellationToken);
                pairing.Finished = true;
                SetPairing(new DevicePairingState(DevicePairingStage.Done, true, pairing.OtherName));
            }
            else
            {
                pairing.Confirmed = true;
                SetPairing(new DevicePairingState(DevicePairingStage.Waiting, false, pairing.OtherName));
            }
        }
        finally
        {
            _pairingGate.Release();
        }

        if (pairing.IsHolder)
        {
            await RefreshAccountIdentityAsync(cancellationToken);
        }
        else
        {
            await TakeIdentityTransfersAsync(cancellationToken);
        }
    }

    /// <summary>The owner says the codes differ (or does not know the other device): nothing is handed over.</summary>
    public async Task RejectDevicePairingAsync(CancellationToken cancellationToken = default)
    {
        PairingSession? pairing;
        await _pairingGate.WaitAsync(cancellationToken);
        try
        {
            pairing = _pairing;
            _pairing = null;
            if (pairing is null || pairing.Finished)
            {
                SetPairing(DevicePairingState.None);
                return;
            }

            SetPairing(new DevicePairingState(
                DevicePairingStage.Failed,
                pairing.IsHolder,
                pairing.OtherName,
                Message: AppLocalization.Translate(pairing.IsHolder
                    ? "Das Gerät wurde nicht bestätigt. Kennst du die Anmeldung nicht, entferne das Gerät in den Einstellungen unter Sicherheit und ändere dein Passwort."
                    : "Dieses Gerät wurde nicht bestätigt. Starte den Abgleich auf deinem anderen Gerät noch einmal; zeigen beide wieder verschiedene Codes, ändere dein Passwort.")));
        }
        finally
        {
            _pairingGate.Release();
        }

        await SendPairingCancelAsync(pairing, cancellationToken);
    }

    /// <summary>
    /// Closes what the comparison shows. A comparison still under way is
    /// called off; one the owner already confirmed on this device goes on in
    /// the background, and so does a QR code another device may just have
    /// scanned.
    /// </summary>
    public async Task CloseDevicePairingAsync(CancellationToken cancellationToken = default)
    {
        PairingSession? abandoned = null;
        await _pairingGate.WaitAsync(cancellationToken);
        try
        {
            if (_pairing is { Finished: false, Confirmed: false } pairing)
            {
                abandoned = pairing;
                _pairing = null;
            }
            else if (_pairing is { Finished: true })
            {
                _pairing = null;
            }

            SetPairing(DevicePairingState.None);
        }
        finally
        {
            _pairingGate.Release();
        }

        if (abandoned is not null)
        {
            await SendPairingCancelAsync(abandoned, cancellationToken);
        }
    }

    /// <summary>
    /// On a device that waits for confirmation: shows its QR code. It
    /// carries a hash of this device's keys and a secret that leaves the
    /// device on no other way than its screen.
    /// </summary>
    public void ShowDevicePairingQr()
    {
        if (_identity is not { } identity || session.User?.Id is not { } self ||
            IdentityStatus != AccountIdentityStatus.AwaitingApproval)
        {
            throw new E2eeException(AppLocalization.Translate("Dieses Gerät wartet nicht auf eine Bestätigung."));
        }

        var secret = _pairingQrSecret ??= DevicePairingCrypto.NewQrSecret();
        SetPairing(new DevicePairingState(
            DevicePairingStage.ShowQr,
            QrText: DevicePairingCrypto.QrText(
                self, identity.DeviceId, identity.PublicKey, identity.SigningPublicKey, identity.KemPublicKey, secret)));
    }

    /// <summary>
    /// On the device that holds the identity: confirms the device whose QR
    /// code was scanned. The code says which keys that device really has;
    /// if the server names others, nothing is handed over.
    /// </summary>
    public async Task ApproveDeviceByQrAsync(string? scannedText, CancellationToken cancellationToken = default)
    {
        var (identity, self, identityKey) = RequireHeldIdentity();
        var qr = DevicePairingCrypto.ParseQr(scannedText)
                 ?? throw new E2eeException(AppLocalization.Translate("Das ist kein Gerätecode von Inferno."));
        if (qr.UserId != self)
        {
            throw new E2eeException(AppLocalization.Translate("Der Code gehört zu einem anderen Konto."));
        }

        if (qr.DeviceId == identity.DeviceId)
        {
            throw new E2eeException(AppLocalization.Translate("Das ist der Code dieses Geräts. Scanne den Code des neuen Geräts."));
        }

        await _pairingGate.WaitAsync(cancellationToken);
        try
        {
            var target = await FindOwnDeviceAsync(qr.DeviceId, cancellationToken);
            var listed = DevicePairingCrypto.KeyHash(self, target.DeviceId, target.PublicKey, target.SigningPublicKey, target.KemPublicKey);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(listed), Encoding.ASCII.GetBytes(qr.KeyHash)))
            {
                ClientLog.Warning("The server names other keys for device {DeviceId} than its QR code.", target.DeviceId);
                throw new E2eeException(AppLocalization.Translate(ServerNamesOtherKeysText));
            }

            var proof = DevicePairingCrypto.TransferProof(qr.Secret, self, identity.DeviceId, target.DeviceId, identity.AccountIdentityPublicKey!);
            await CertifyAndHandOverAsync(
                self, identity, identityKey, target.DeviceId, target.PublicKey, target.SigningPublicKey, target.KemPublicKey, proof, cancellationToken);
            _pairing = null;
            SetPairing(new DevicePairingState(DevicePairingStage.Done, true, target.Name));
        }
        finally
        {
            _pairingGate.Release();
        }

        await RefreshAccountIdentityAsync(cancellationToken);
    }

    private async Task OnPairingStartAsync(
        LocalIdentity identity,
        Guid fromDeviceId,
        PairingMessage message,
        CancellationToken cancellationToken)
    {
        // Only a device that waits takes part, and a comparison the owner
        // already confirmed here is not replaced by a later one.
        if (IdentityStatus != AccountIdentityStatus.AwaitingApproval ||
            string.IsNullOrWhiteSpace(message.Commit) ||
            _pairing is { IsHolder: true } or { Confirmed: true })
        {
            return;
        }

        var own = await api.GetMyDeviceKeysAsync(cancellationToken);
        var holder = own.FirstOrDefault(key => key.DeviceId == fromDeviceId && key.RevokedAt is null);
        if (holder is null || IdentityKeyOf(own) is not { } serverKey)
        {
            return;
        }

        var random = DevicePairingCrypto.NewRandom();
        _pairing = new PairingSession(
            message.SessionId,
            IsHolder: false,
            holder.DeviceId,
            holder.Name,
            holder.PublicKey,
            holder.SigningPublicKey,
            holder.KemPublicKey,
            serverKey,
            message.Commit,
            PairingClock())
        {
            NewRandom = random
        };
        await SendPairingAsync(
            identity.DeviceId,
            holder.DeviceId,
            new PairingMessage("reply", message.SessionId, Random: Convert.ToBase64String(random)),
            cancellationToken);
    }

    private async Task OnPairingReplyAsync(
        Guid self,
        LocalIdentity identity,
        Guid fromDeviceId,
        PairingMessage message,
        CancellationToken cancellationToken)
    {
        // The first answer counts and no other: after this device revealed
        // its value, a second one could be chosen to make the codes fit.
        if (_pairing is not { IsHolder: true, NewRandom: null, HolderRandom: { } holderRandom } pairing ||
            pairing.SessionId != message.SessionId ||
            pairing.OtherDeviceId != fromDeviceId ||
            DecodeRandom(message.Random) is not { } random)
        {
            return;
        }

        pairing.NewRandom = random;
        pairing.Code = DevicePairingCrypto.Code(ViewOf(self, identity, pairing));
        await SendPairingAsync(
            identity.DeviceId,
            pairing.OtherDeviceId,
            new PairingMessage("reveal", pairing.SessionId, Random: Convert.ToBase64String(holderRandom)),
            cancellationToken);
        SetPairing(new DevicePairingState(
            DevicePairingStage.Compare,
            true,
            pairing.OtherName,
            DevicePairingCrypto.FormatCode(pairing.Code)));
    }

    private void OnPairingReveal(Guid self, LocalIdentity identity, Guid fromDeviceId, PairingMessage message)
    {
        if (_pairing is not { IsHolder: false, HolderRandom: null } pairing ||
            pairing.SessionId != message.SessionId ||
            pairing.OtherDeviceId != fromDeviceId)
        {
            return;
        }

        if (DecodeRandom(message.Random) is not { } random ||
            !DevicePairingCrypto.IsCommitTo(pairing.Commit, random, pairing.SessionId, pairing.OtherDeviceId))
        {
            // The value is not the one fixed at the start: somebody tried
            // to choose it after seeing this device's.
            ClientLog.Warning("A device comparison revealed another value than it had committed to.");
            _pairing = null;
            SetPairing(new DevicePairingState(
                DevicePairingStage.Failed,
                false,
                pairing.OtherName,
                Message: AppLocalization.Translate("Der Abgleich ist fehlgeschlagen. Starte ihn auf deinem anderen Gerät noch einmal; passiert das wieder, ändere dein Passwort.")));
            return;
        }

        pairing.HolderRandom = random;
        pairing.Code = DevicePairingCrypto.Code(ViewOf(self, identity, pairing));
        SetPairing(new DevicePairingState(
            DevicePairingStage.Compare,
            false,
            pairing.OtherName,
            DevicePairingCrypto.FormatCode(pairing.Code)));
    }

    private void OnPairingCancel(Guid fromDeviceId, PairingMessage message)
    {
        if (_pairing is not { } pairing || pairing.SessionId != message.SessionId || pairing.OtherDeviceId != fromDeviceId)
        {
            return;
        }

        _pairing = null;
        if (pairing is { IsHolder: false, Code: null })
        {
            // Nothing of it was on this screen yet.
            return;
        }

        SetPairing(new DevicePairingState(
            DevicePairingStage.Failed,
            pairing.IsHolder,
            pairing.OtherName,
            Message: AppLocalization.Translate(pairing.Finished
                ? "Auf dem anderen Gerät wurde „Stimmt nicht“ gewählt. Waren die Codes wirklich verschieden, entferne das Gerät in den Einstellungen unter Sicherheit und ändere dein Passwort."
                : "Der Abgleich wurde auf dem anderen Gerät abgebrochen.")));
    }

    /// <summary>
    /// Whether this device takes the identity a transfer carries, and if so
    /// the identity's private key. Two things allow it: a comparison the
    /// owner confirmed here, with the very device the transfer comes from,
    /// or the proof that the sender read this device's QR code.
    /// </summary>
    private AccountKeyBundle? OpenIdentityTransfer(
        IdentityTransferDto transfer,
        Guid self,
        LocalIdentity identity,
        string serverKey,
        IReadOnlyList<DeviceKeyDto> own)
    {
        if (_pairing is { IsHolder: false, Confirmed: true } pairing &&
            pairing.OtherDeviceId == transfer.FromDeviceId &&
            string.Equals(pairing.IdentityPublicKey, serverKey, StringComparison.Ordinal))
        {
            var compared = OwnReceiveKeys(identity)
                .Select(keys => AccountIdentityCrypto.TryUnwrapForDevice(
                    transfer.Envelope,
                    self,
                    pairing.OtherDeviceId,
                    pairing.OtherSigningPublicKey,
                    identity.DeviceId,
                    keys))
                .FirstOrDefault(bundle => bundle is not null);
            if (compared is not null &&
                string.Equals(AccountIdentityCrypto.PublicKeyOf(compared.IdentityPrivateKey), serverKey, StringComparison.Ordinal))
            {
                return compared;
            }
        }

        if (transfer.Proof is null || _pairingQrSecret is not { } secret ||
            own.FirstOrDefault(key => key.DeviceId == transfer.FromDeviceId && key.RevokedAt is null) is not { } sender)
        {
            return null;
        }

        var scanned = OwnReceiveKeys(identity)
            .Select(keys => AccountIdentityCrypto.TryUnwrapForDevice(
                transfer.Envelope,
                self,
                sender.DeviceId,
                sender.SigningPublicKey,
                identity.DeviceId,
                keys))
            .FirstOrDefault(bundle => bundle is not null);
        return scanned is not null &&
               string.Equals(AccountIdentityCrypto.PublicKeyOf(scanned.IdentityPrivateKey), serverKey, StringComparison.Ordinal) &&
               DevicePairingCrypto.IsTransferProof(transfer.Proof, secret, self, sender.DeviceId, identity.DeviceId, serverKey)
            ? scanned
            : null;
    }

    /// <summary>
    /// Transfers are handed out by the server once. One that arrives before
    /// the owner confirmed the comparison here is kept until then.
    /// </summary>
    private IdentityTransferDto[] HoldIdentityTransfers(IReadOnlyList<IdentityTransferDto> arrived)
    {
        lock (_heldTransfers)
        {
            var now = PairingClock();
            _heldTransfers.RemoveAll(transfer => now - transfer.CreatedAt > PairingLifetime);
            _heldTransfers.AddRange(arrived);
            if (_heldTransfers.Count > MaxHeldTransfers)
            {
                _heldTransfers.RemoveRange(0, _heldTransfers.Count - MaxHeldTransfers);
            }

            return [.. _heldTransfers];
        }
    }

    /// <summary>This device took the identity: whatever the comparison still showed is done.</summary>
    private void FinishPairingOnNewDevice(Guid fromDeviceId, IReadOnlyList<DeviceKeyDto> own)
    {
        lock (_heldTransfers)
        {
            _heldTransfers.Clear();
        }

        _pairing = null;
        _pairingQrSecret = null;
        if (Pairing.Stage != DevicePairingStage.None)
        {
            SetPairing(new DevicePairingState(
                DevicePairingStage.Done,
                false,
                own.FirstOrDefault(key => key.DeviceId == fromDeviceId)?.Name));
        }
    }

    private void ResetDevicePairing()
    {
        lock (_heldTransfers)
        {
            _heldTransfers.Clear();
        }

        _pairing = null;
        _pairingQrSecret = null;
        SetPairing(DevicePairingState.None);
    }

    private async Task CertifyAndHandOverAsync(
        Guid self,
        LocalIdentity identity,
        string identityKey,
        Guid targetDeviceId,
        string targetPublicKey,
        string targetSigningPublicKey,
        string targetKemPublicKey,
        string? proof,
        CancellationToken cancellationToken)
    {
        // For the keys that were compared, not for what the server names now.
        var certificate = AccountIdentityCrypto.CertifyDevice(
            identityKey, self, targetDeviceId, targetPublicKey, targetSigningPublicKey, targetKemPublicKey);
        await api.CertifyDeviceAsync(targetDeviceId, new DeviceCertificateRequest(certificate), cancellationToken);
        var bundle = HeldBundle(identity)
                     ?? throw new E2eeException(AppLocalization.Translate("Dieses Gerät hält die Schlüssel deines Kontos nicht."));
        var envelope = AccountIdentityCrypto.WrapForDevice(
            bundle,
            self,
            identity.DeviceId,
            identity.SigningPrivateKey,
            targetDeviceId,
            new HybridRecipient(targetPublicKey, targetKemPublicKey));
        await api.SendIdentityTransferAsync(
            new IdentityTransferRequest(identity.DeviceId, targetDeviceId, envelope, proof),
            cancellationToken);
        ClientLog.Information("Confirmed the account's device {DeviceId} and handed the identity over.", targetDeviceId);

        // The server learns that the new device holds the current vault key:
        // removing it later makes the next one.
        await RefreshVaultAsync(cancellationToken);
    }

    private (LocalIdentity Identity, Guid Self, string IdentityKey) RequireHeldIdentity()
    {
        if (_identity is not { } identity || session.User?.Id is not { } self)
        {
            throw new InvalidOperationException("The E2EE device key is not ready.");
        }

        if (identity.AccountIdentityPrivateKey is not { } identityKey || identity.AccountIdentityPublicKey is null ||
            IdentityStatus != AccountIdentityStatus.Certified)
        {
            throw new E2eeException(AppLocalization.Translate("Dieses Gerät hält die Konto-Identität nicht."));
        }

        return (identity, self, identityKey);
    }

    private async Task<DeviceKeyDto> FindOwnDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
        (await api.GetMyDeviceKeysAsync(cancellationToken)).FirstOrDefault(key => key.DeviceId == deviceId && key.RevokedAt is null)
        ?? throw new E2eeException(AppLocalization.Translate("Das Gerät ist nicht mehr angemeldet."));

    private static DevicePairingView ViewOf(Guid self, LocalIdentity identity, PairingSession pairing) =>
        pairing.IsHolder
            ? new DevicePairingView(
                self,
                pairing.SessionId,
                identity.DeviceId,
                identity.PublicKey,
                identity.SigningPublicKey,
                identity.KemPublicKey,
                pairing.OtherDeviceId,
                pairing.OtherPublicKey,
                pairing.OtherSigningPublicKey,
                pairing.OtherKemPublicKey,
                pairing.IdentityPublicKey,
                pairing.Commit,
                pairing.HolderRandom!,
                pairing.NewRandom!)
            : new DevicePairingView(
                self,
                pairing.SessionId,
                pairing.OtherDeviceId,
                pairing.OtherPublicKey,
                pairing.OtherSigningPublicKey,
                pairing.OtherKemPublicKey,
                identity.DeviceId,
                identity.PublicKey,
                identity.SigningPublicKey,
                identity.KemPublicKey,
                pairing.IdentityPublicKey,
                pairing.Commit,
                pairing.HolderRandom!,
                pairing.NewRandom!);

    private Task SendPairingAsync(Guid fromDeviceId, Guid targetDeviceId, PairingMessage message, CancellationToken cancellationToken) =>
        api.SendDevicePairingMessageAsync(
            new DevicePairingMessageRequest(fromDeviceId, targetDeviceId, JsonSerializer.Serialize(message, PairingJsonOptions)),
            cancellationToken);

    private async Task SendPairingCancelAsync(PairingSession? pairing, CancellationToken cancellationToken)
    {
        if (pairing is null || pairing.Finished || _identity is not { } identity)
        {
            return;
        }

        try
        {
            await SendPairingAsync(identity.DeviceId, pairing.OtherDeviceId, new PairingMessage("cancel", pairing.SessionId), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The other side then waits until its comparison runs out.
            ClientLog.Warning(exception, "Could not tell the other device that the comparison was called off.");
        }
    }

    private static PairingMessage? ParsePairingMessage(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload) || payload.Length > DevicePairingCrypto.MaxMessageLength)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PairingMessage>(payload, PairingJsonOptions) is { Type: not null } message &&
                   message.SessionId != Guid.Empty
                ? message
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static byte[]? DecodeRandom(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64)
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(value);
            return bytes.Length == DevicePairingCrypto.RandomLength ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void SetPairing(DevicePairingState state)
    {
        if (Pairing == state)
        {
            return;
        }

        Pairing = state;
        DevicePairingChanged?.Invoke();
    }

    private sealed record PairingMessage(
        [property: JsonPropertyName("t")] string Type,
        [property: JsonPropertyName("s")] Guid SessionId,
        [property: JsonPropertyName("c")] string? Commit = null,
        [property: JsonPropertyName("r")] string? Random = null);

    /// <summary>One comparison, as this device sees it. Changed only under <see cref="_pairingGate"/>.</summary>
    private sealed record PairingSession(
        Guid SessionId,
        bool IsHolder,
        Guid OtherDeviceId,
        string OtherName,
        string OtherPublicKey,
        string OtherSigningPublicKey,
        string OtherKemPublicKey,
        string IdentityPublicKey,
        string Commit,
        DateTimeOffset StartedAt)
    {
        private volatile bool _confirmed;
        private volatile bool _finished;

        public byte[]? HolderRandom { get; set; }

        public byte[]? NewRandom { get; set; }

        public string? Code { get; set; }

        /// <summary>On the new device: the owner said the codes are the same.</summary>
        public bool Confirmed
        {
            get => _confirmed;
            set => _confirmed = value;
        }

        /// <summary>On the holder: the identity was handed over.</summary>
        public bool Finished
        {
            get => _finished;
            set => _finished = value;
        }
    }
}
