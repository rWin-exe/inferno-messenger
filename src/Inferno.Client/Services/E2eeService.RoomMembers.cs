using System.Security.Cryptography;
using System.Text;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

public enum RoomMemberListState
{
    /// <summary>The list the owner signed holds: only the members it gives get copies.</summary>
    Verified,

    /// <summary>Something does not hold, or the list is missing; nothing is encrypted until it does.</summary>
    Invalid
}

/// <summary>
/// For a room this account owns (see <see cref="E2eeService.GetRoomAdmissionAsync"/>):
/// who the signed list makes members, and whom the server lists without
/// that. Those get no copies until the owner takes them in.
/// </summary>
public sealed record RoomAdmission(
    bool Applies,
    IReadOnlySet<Guid> Admitted,
    IReadOnlyList<ChannelMemberDto> NotAdmitted)
{
    public static RoomAdmission None { get; } = new(false, new HashSet<Guid>(), []);
}

/// <param name="Members">
/// Who the list makes members (<see cref="RoomMemberListCrypto.EffectiveMembers"/>):
/// the accounts it names and those who proved the room's code, without the
/// accounts the owner removed. Empty unless <see cref="RoomMemberListState.Verified"/>.
/// </param>
public sealed record RoomMemberListResult(
    RoomMemberListState State,
    IReadOnlySet<Guid> Members,
    string? Problem = null);

/// <summary>
/// Private rooms: their codes (<see cref="RoomInviteCrypto"/>) and the member
/// lists their owners sign (<see cref="RoomMemberListCrypto"/>). The owner's
/// app draws the code and signs the first list before the server hears of
/// the room. Whoever joins with the code proves it for their account, and
/// every member's app counts them in by that proof: nobody waits for the
/// owner, and a member the server adds on its own has no proof.
/// </summary>
public sealed partial class E2eeService
{
    /// <summary>
    /// The server refused a list because the room changed meanwhile; signing
    /// again on the newer state is tried this often in all.
    /// </summary>
    private const int MaxRoomListAttempts = 3;

    /// <summary>
    /// Raised after encrypting for a private room when members the server
    /// lists were left out because the room's list does not make them
    /// members: they did not join with the code, and the owner did not take
    /// them in, or removed them (room, their display names).
    /// </summary>
    public event Action<Guid, IReadOnlyList<string>>? RoomMembersNotAdmitted;

    /// <summary>
    /// Raised after encrypting for a private room when members were left out
    /// because they have no device that could decrypt (room, their display
    /// names): they will not be able to read that message later either.
    /// </summary>
    public event Action<Guid, IReadOnlyList<string>>? RoomMembersWithoutDevice;

    /// <summary>
    /// Raised after encrypting for a private room whose list does not make
    /// this account a member: the others do not encrypt for it.
    /// </summary>
    public event Action<Guid>? SelfNotAdmittedInRoom;

    /// <summary>
    /// This device can sign the member lists of the account's rooms: it holds
    /// the account identity. Creating a room, replacing its code and taking
    /// members in or out need that.
    /// </summary>
    public bool CanSignRoomMemberLists => session.User is not null && _identity?.AccountIdentityPrivateKey is not null;

    /// <summary>
    /// True when this device accepted a signed member list for the room: it
    /// is private, whatever the server lists it as later.
    /// </summary>
    public bool RemembersPrivateRoom(Guid channelId)
    {
        lock (_storeGate)
        {
            return _identity?.RoomMemberLists.ContainsKey(channelId) == true;
        }
    }

    /// <summary>
    /// Creates a private room: draws its code, picks its id and signs the
    /// first member list (this account and the code's invitation) before the
    /// server hears of it. Returns the room and the code, for the owner to
    /// share; the server gets only the code's lookup value.
    /// </summary>
    public async Task<(ChannelDto Channel, string Code)> CreatePrivateRoomAsync(
        string name,
        string topic,
        CancellationToken cancellationToken = default)
    {
        var (self, identityKey) = RoomListSigner();
        var code = RoomInviteCrypto.NewCode();
        var secret = RoomInviteCrypto.Parse(code)!;
        try
        {
            var channelId = Guid.NewGuid();
            var list = RoomMemberListCrypto.Sign(
                identityKey,
                channelId,
                self,
                1,
                DateTimeOffset.UtcNow,
                [self],
                [RoomInviteCrypto.Ticket(secret)],
                []);
            var channel = await api.CreatePrivateRoomAsync(
                new PrivateRoomCreateRequest(channelId, name, topic, RoomInviteCrypto.Lookup(secret), list),
                cancellationToken);
            RememberRoomMemberList(channelId, self, list);
            return (channel, code);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>
    /// Joins a private room with its code. The server finds the room by the
    /// code's lookup value; the proof shows that this account knows the code,
    /// and every member's app counts it in by that, at once. Text that is no
    /// code is refused here, without a request.
    /// </summary>
    public async Task<ChannelDto> JoinPrivateRoomAsync(string code, CancellationToken cancellationToken = default)
    {
        var secret = RoomInviteCrypto.Parse(new string(code.Where(character => !char.IsWhiteSpace(character)).ToArray()))
                     ?? throw new E2eeException(AppLocalization.Translate(
                         "Das ist kein Raumcode. Ein Raumcode hat sechs Gruppen aus je vier Zeichen (A–Z und 2–7)."));
        try
        {
            var self = session.User?.Id
                       ?? throw new E2eeException(AppLocalization.Translate("Kein angemeldetes Konto für die Verschlüsselung."));
            var channel = await api.JoinPrivateRoomAsync(
                new JoinPrivateRoomRequest(RoomInviteCrypto.Lookup(secret), RoomInviteCrypto.ProveJoin(secret, self)),
                cancellationToken);
            ForgetSendKeys(channel.Id);
            return channel;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>
    /// Replaces the code of a room this account owns and returns the new one.
    /// The proofs made for the old code go with it, so the new list names
    /// everyone who is a member now: nobody loses their place, and the old
    /// code admits nobody any more. Members who join meanwhile make the server
    /// refuse; then the list is signed again on the newer state.
    /// </summary>
    public async Task<string> RotateRoomCodeAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        var (self, identityKey) = RoomListSigner();
        for (var attempt = 1; ; attempt++)
        {
            var membershipTask = OwnMembershipAsync(channelId, self, cancellationToken);
            var roomTask = api.GetChannelMembersAsync(channelId, cancellationToken);
            await Task.WhenAll(membershipTask, roomTask);
            var membership = await membershipTask;

            // Who is a member by the list now and still in the room; one who
            // left drops out of the list with the old code.
            var inRoom = (await roomTask).Select(member => member.UserId).ToHashSet();
            var members = RoomMemberListCrypto.EffectiveMembers(membership.List, membership.Joins).Where(inRoom.Contains);

            var code = RoomInviteCrypto.NewCode();
            var secret = RoomInviteCrypto.Parse(code)!;
            try
            {
                var list = RoomMemberListCrypto.Sign(
                    identityKey,
                    channelId,
                    self,
                    NextRoomListVersion(channelId, membership.List),
                    DateTimeOffset.UtcNow,
                    members,
                    [RoomInviteCrypto.Ticket(secret)],
                    membership.List.Excluded);
                await api.RotateRoomCodeAsync(
                    channelId,
                    new RotateRoomCodeRequest(RoomInviteCrypto.Lookup(secret), list),
                    cancellationToken);
                ForgetSendKeys(channelId);
                RememberRoomMemberList(channelId, self, list);
                return code;
            }
            catch (ApiException exception) when (exception.Code == "member_list_outdated" && attempt < MaxRoomListAttempts)
            {
                ClientLog.Information("The room {ChannelId} changed while its code was replaced; signing again.", channelId);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }
    }

    /// <summary>
    /// Signs a new member list for a room this account owns: the current one
    /// naming <paramref name="add"/> as well and excluding
    /// <paramref name="remove"/>, with its invitations as they are.
    /// </summary>
    public async Task ConfirmRoomMembersAsync(
        Guid channelId,
        IEnumerable<Guid> add,
        IEnumerable<Guid> remove,
        CancellationToken cancellationToken = default)
    {
        var (self, identityKey) = RoomListSigner();
        var current = (await OwnMembershipAsync(channelId, self, cancellationToken)).List;
        await SignRoomMemberListAsync(channelId, self, identityKey, current, add, remove, cancellationToken);
    }

    /// <summary>The owner added a member from this device: the signed list names them at once.</summary>
    public async Task AddToRoomMemberListAsync(Guid channelId, Guid userId, CancellationToken cancellationToken = default)
    {
        var (self, identityKey) = RoomListSigner();
        var current = (await OwnMembershipAsync(channelId, self, cancellationToken)).List;
        if (!current.MemberIds.Contains(userId))
        {
            await SignRoomMemberListAsync(channelId, self, identityKey, current, [userId], [], cancellationToken);
        }
    }

    /// <summary>
    /// The owner removes a member: the signed list excludes them, so neither
    /// a proof they still hold nor the server brings them back.
    /// </summary>
    public async Task RemoveFromRoomMemberListAsync(Guid channelId, Guid userId, CancellationToken cancellationToken = default)
    {
        var (self, identityKey) = RoomListSigner();
        var current = (await OwnMembershipAsync(channelId, self, cancellationToken)).List;
        if (!current.Excluded.Contains(userId))
        {
            await SignRoomMemberListAsync(channelId, self, identityKey, current, [], [userId], cancellationToken);
        }
    }

    /// <summary>
    /// For a room this account owns: who the signed list and the proofs make
    /// members, and whom the server lists without that.
    /// <see cref="RoomAdmission.None"/> for rooms of others, or without the
    /// account identity on this device.
    /// </summary>
    public async Task<RoomAdmission> GetRoomAdmissionAsync(
        Guid channelId,
        IReadOnlyList<ChannelMemberDto>? members = null,
        CancellationToken cancellationToken = default)
    {
        if (IdentityStatus != AccountIdentityStatus.Certified ||
            session.User?.Id is not { } self)
        {
            return RoomAdmission.None;
        }

        members ??= await api.GetChannelMembersAsync(channelId, cancellationToken);
        if (members.FirstOrDefault(member => member.IsOwner)?.UserId != self)
        {
            return RoomAdmission.None;
        }

        var membership = await OwnMembershipAsync(channelId, self, cancellationToken);
        var admitted = RoomMemberListCrypto.EffectiveMembers(membership.List, membership.Joins);
        return new RoomAdmission(true, admitted, members.Where(member => !admitted.Contains(member.UserId)).ToArray());
    }

    /// <summary>
    /// Who may take part in the call of the private room
    /// <paramref name="channelId"/>: the members the server lists whom the
    /// owner's signed list makes members, checked as for the room's text (the
    /// owner as first seen, the signature, never an older list). Only they get
    /// the key of the call, and a key is taken only from them
    /// (<see cref="VoiceE2eeManager"/>): whom the server lets into the call on
    /// its own hears and sees nothing.
    /// </summary>
    public async Task<RoomMemberListResult> GetRoomMembersAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        var memberTask = api.GetChannelMembersAsync(channelId, cancellationToken);
        var membershipTask = api.GetRoomMembershipAsync(channelId, cancellationToken);
        await Task.WhenAll(memberTask, membershipTask);
        var members = await memberTask;
        var result = await CheckRoomMemberListAsync(channelId, members, await membershipTask, cancellationToken);

        // As for text: whom the server no longer lists gets nothing either.
        var listed = members.Select(member => member.UserId).ToHashSet();
        return result.State == RoomMemberListState.Verified
            ? result with { Members = result.Members.Where(listed.Contains).ToHashSet() }
            : result;
    }

    /// <summary>
    /// Decides who may get copies in a private room: the members the owner's
    /// list gives (<see cref="RoomMemberListCrypto.EffectiveMembers"/>), once
    /// it holds. <paramref name="remembered"/> is what this device noted for
    /// the room before ("owner|version|hash"): the owner seen first, and the
    /// newest list accepted.
    /// </summary>
    internal static RoomMemberListResult EvaluateRoomMemberList(
        RoomMembershipDto? membership,
        Guid channelId,
        Guid ownerId,
        string? ownerIdentityKey,
        string? pinnedOwnerIdentity,
        string? remembered)
    {
        var (rememberedOwner, _, _) = ParseRemembered(remembered);
        if (rememberedOwner is { } earlierOwner && earlierOwner != ownerId)
        {
            return InvalidRoomList("Der Server nennt für diesen Raum einen anderen Besitzer als zuvor.");
        }

        // Every private room has a list from its creation on: without one,
        // only the server could say who gets copies.
        if (membership?.List is not { } list)
        {
            return InvalidRoomList("Die Mitgliederliste dieses Raums fehlt.");
        }

        if (string.IsNullOrWhiteSpace(ownerIdentityKey))
        {
            return InvalidRoomList("Der Besitzer dieses Raums hat keine Konto-Identität.");
        }

        if (pinnedOwnerIdentity is not null &&
            !string.Equals(pinnedOwnerIdentity, DeviceKeyLedger.IdentityPinOf(ownerIdentityKey), StringComparison.Ordinal))
        {
            return InvalidRoomList("Die Sicherheitsnummer des Raumbesitzers hat sich geändert. Vergleiche sie und bestätige die Änderung zuerst.");
        }

        if (!RoomMemberListCrypto.Verify(ownerIdentityKey, channelId, ownerId, list))
        {
            return InvalidRoomList("Die Mitgliederliste dieses Raums ist nicht vom Besitzer signiert.");
        }

        if (IsOlderThanRemembered(list, remembered))
        {
            return InvalidRoomList("Der Server zeigt eine ältere Mitgliederliste dieses Raums als zuvor.");
        }

        return new RoomMemberListResult(
            RoomMemberListState.Verified,
            RoomMemberListCrypto.EffectiveMembers(list, membership.Joins ?? []));
    }

    private static RoomMemberListResult InvalidRoomList(string problem) =>
        new(RoomMemberListState.Invalid, new HashSet<Guid>(), problem);

    internal static string RememberedValue(Guid ownerId, SignedMemberListDto list) =>
        $"{ownerId:N}|{list.Version}|{ListHash(list)}";

    private static (Guid? Owner, long Version, string? Hash) ParseRemembered(string? remembered)
    {
        var parts = remembered?.Split('|');
        if (parts is not { Length: 3 } || !Guid.TryParseExact(parts[0], "N", out var owner))
        {
            return (null, 0, null);
        }

        return (owner, long.TryParse(parts[1], out var version) ? version : 0, parts[2]);
    }

    /// <summary>Everything a list says: another list under the same version is noticed, whichever part differs.</summary>
    private static string ListHash(SignedMemberListDto list) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{string.Join(',', list.MemberIds.Select(id => id.ToString("N")))}\n" +
            $"{string.Join(',', list.Tickets)}\n" +
            $"{string.Join(',', list.Excluded.Select(id => id.ToString("N")))}")));

    internal static bool IsOlderThanRemembered(SignedMemberListDto list, string? remembered)
    {
        var (_, version, hash) = ParseRemembered(remembered);
        return list.Version < version ||
               (list.Version == version && !string.Equals(hash, ListHash(list), StringComparison.Ordinal));
    }

    /// <summary>Checks the room's signed member list and the proofs with it, and remembers what it accepted.</summary>
    private async Task<RoomMemberListResult> CheckRoomMemberListAsync(
        Guid channelId,
        IReadOnlyList<ChannelMemberDto> members,
        RoomMembershipDto? membership,
        CancellationToken cancellationToken)
    {
        if (members.FirstOrDefault(member => member.IsOwner) is not { } owner)
        {
            return InvalidRoomList("Der Server nennt keinen Besitzer für diesen Raum.");
        }

        var ownerKeys = await api.GetUserDeviceKeysAsync(owner.UserId, cancellationToken);
        _ledger.Introduce(owner.UserId, ownerKeys.Select(Ref));
        var result = EvaluateRoomMemberList(
            membership,
            channelId,
            owner.UserId,
            IdentityKeyOf(ownerKeys),
            _ledger.PinnedIdentity(owner.UserId),
            _identity?.RoomMemberLists.GetValueOrDefault(channelId));
        if (result.State == RoomMemberListState.Verified && membership is not null)
        {
            RememberRoomMemberList(channelId, owner.UserId, membership.List);
        }

        return result;
    }

    private void RememberRoomMemberList(Guid channelId, Guid ownerId, SignedMemberListDto list)
    {
        var value = RememberedValue(ownerId, list);
        lock (_storeGate)
        {
            if (_identity is not { } identity || _identityUserId is not { } userId)
            {
                return;
            }

            // Never back to an older list: of two checks that overlap, the
            // one that read the older list must not undo the newer.
            if (identity.RoomMemberLists.TryGetValue(channelId, out var existing) &&
                (string.Equals(existing, value, StringComparison.Ordinal) || ParseRemembered(existing).Version > list.Version))
            {
                return;
            }

            identity.RoomMemberLists[channelId] = value;
            RememberLedgerIn(identity);
            PersistIdentity(identity, userId);
        }
    }

    /// <summary>This account and its identity key, which signs its rooms' lists: only a device that holds the identity can.</summary>
    private (Guid Self, string IdentityKey) RoomListSigner() =>
        session.User?.Id is { } self && _identity?.AccountIdentityPrivateKey is { } identityKey
            ? (self, identityKey)
            : throw new E2eeException(AppLocalization.Translate("Bestätige dieses Gerät zuerst mit einem deiner anderen Geräte."));

    /// <summary>
    /// The room's list and proofs, if this account's identity signed the list
    /// and it is not older than the one this device saw last. An older list
    /// of its own would bring back members removed since.
    /// </summary>
    private async Task<RoomMembershipDto> OwnMembershipAsync(Guid channelId, Guid self, CancellationToken cancellationToken)
    {
        var membership = await api.GetRoomMembershipAsync(channelId, cancellationToken);
        var problem = membership is null
            ? "Die Mitgliederliste dieses Raums fehlt."
            : !RoomMemberListCrypto.Verify(_identity?.AccountIdentityPublicKey, channelId, self, membership.List)
                ? "Die Mitgliederliste dieses Raums ist nicht vom Besitzer signiert."
                : IsOlderThanRemembered(membership.List, _identity?.RoomMemberLists.GetValueOrDefault(channelId))
                    ? "Der Server zeigt eine ältere Mitgliederliste dieses Raums als zuvor."
                    : null;
        return problem is null ? membership! : throw new E2eeException(AppLocalization.Translate(problem));
    }

    private long NextRoomListVersion(Guid channelId, SignedMemberListDto current) =>
        Math.Max(current.Version, ParseRemembered(_identity?.RoomMemberLists.GetValueOrDefault(channelId)).Version) + 1;

    private async Task SignRoomMemberListAsync(
        Guid channelId,
        Guid self,
        string identityKey,
        SignedMemberListDto current,
        IEnumerable<Guid> add,
        IEnumerable<Guid> remove,
        CancellationToken cancellationToken)
    {
        var added = add.ToHashSet();
        var removed = remove.ToHashSet();
        var list = RoomMemberListCrypto.Sign(
            identityKey,
            channelId,
            self,
            NextRoomListVersion(channelId, current),
            DateTimeOffset.UtcNow,
            current.MemberIds.Concat(added).Where(id => !removed.Contains(id)),
            current.Tickets,
            current.Excluded.Where(id => !added.Contains(id)).Concat(removed));
        await api.SetRoomMemberListAsync(channelId, list, cancellationToken);
        ForgetSendKeys(channelId);
        RememberRoomMemberList(channelId, self, list);
        ClientLog.Information("Signed member list version {Version} for room {ChannelId}.", list.Version, channelId);
    }

    private void ReportNotAdmitted(Guid channelId, IReadOnlyList<ChannelMemberDto> notAdmitted, bool selfNotAdmitted)
    {
        if (notAdmitted.Count > 0)
        {
            RoomMembersNotAdmitted?.Invoke(channelId, notAdmitted.Select(member => member.DisplayName).ToArray());
        }

        if (selfNotAdmitted)
        {
            SelfNotAdmittedInRoom?.Invoke(channelId);
        }
    }

    private static string RoomMemberProblem(RoomMemberListResult result) =>
        AppLocalization.Translate(result.Problem ?? "Die Mitgliederliste dieses Raums ist nicht prüfbar.");
}
