using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Room codes the server never sees: the code gives a lookup value and an
/// invitation key pair; whoever knows the code proves it for their account,
/// and every member's app checks the proof against the owner's signed list.
/// </summary>
public sealed class RoomInviteCryptoTests
{
    private static readonly Guid Room = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Joiner = Guid.NewGuid();
    private static readonly E2eeKeyPair OwnerIdentity = AccountIdentityCrypto.Generate();

    [Fact]
    public void A_code_has_120_bits_in_six_groups_and_reads_back_however_it_is_typed()
    {
        var code = RoomInviteCrypto.NewCode();

        Assert.Matches("^[A-Z2-7]{4}(-[A-Z2-7]{4}){5}$", code);
        var secret = RoomInviteCrypto.Parse(code)!;
        Assert.Equal(RoomInviteCrypto.CodeBytes, secret.Length);
        Assert.Equal(secret, RoomInviteCrypto.Parse(code.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal)));
        Assert.Equal(code, RoomInviteCrypto.Format(secret));

        // As messengers and people pass it on: other dashes, line breaks,
        // digits that look like letters.
        Assert.Equal(secret, RoomInviteCrypto.Parse(code.Replace("-", "\u2013", StringComparison.Ordinal)));
        Assert.Equal(secret, RoomInviteCrypto.Parse(code.Replace("-", "\n", StringComparison.Ordinal)));
        Assert.Equal(secret, RoomInviteCrypto.Parse(code.Replace('O', '0').Replace('I', '1').Replace('B', '8')));

        Assert.Null(RoomInviteCrypto.Parse(code[..^1]));
        Assert.Null(RoomInviteCrypto.Parse(code + "A"));
        Assert.Null(RoomInviteCrypto.Parse("ABCD-EFGH-IJKL"));
        Assert.Null(RoomInviteCrypto.Parse(null));
        Assert.NotEqual(code, RoomInviteCrypto.NewCode());
    }

    [Fact]
    public void Lookup_and_invitation_follow_from_the_code_and_tell_nothing_about_each_other()
    {
        var secret = RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!;
        var other = RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!;

        Assert.Equal(RoomInviteCrypto.Lookup(secret), RoomInviteCrypto.Lookup(secret.ToArray()));
        Assert.Equal(RoomInviteCrypto.Ticket(secret), RoomInviteCrypto.Ticket(secret.ToArray()));
        Assert.NotEqual(RoomInviteCrypto.Lookup(secret), RoomInviteCrypto.Lookup(other));
        Assert.NotEqual(RoomInviteCrypto.Ticket(secret), RoomInviteCrypto.Ticket(other));
        Assert.NotEqual(RoomInviteCrypto.Lookup(secret), RoomInviteCrypto.Ticket(secret));
        Assert.True(RoomInviteCrypto.IsLookup(RoomInviteCrypto.Lookup(secret)));
        Assert.True(RoomInviteCrypto.IsTicket(RoomInviteCrypto.Ticket(secret)));
    }

    [Fact]
    public void A_proof_counts_for_its_account_and_its_invitation_only()
    {
        var secret = RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!;
        var ticket = RoomInviteCrypto.Ticket(secret);
        var proof = RoomInviteCrypto.ProveJoin(secret, Joiner);

        Assert.True(RoomInviteCrypto.VerifyJoin(ticket, Joiner, proof));

        // Somebody else cannot use it, nor can it be shown for another room.
        Assert.False(RoomInviteCrypto.VerifyJoin(ticket, Guid.NewGuid(), proof));
        var otherRoom = RoomInviteCrypto.Ticket(RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!);
        Assert.False(RoomInviteCrypto.VerifyJoin(otherRoom, Joiner, proof));

        // Without the code there is no proof: a signature of another key, a
        // damaged one, or none at all.
        var guessed = RoomInviteCrypto.ProveJoin(RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!, Joiner);
        Assert.False(RoomInviteCrypto.VerifyJoin(ticket, Joiner, guessed));
        var damaged = Convert.FromBase64String(proof);
        damaged[10] ^= 1;
        Assert.False(RoomInviteCrypto.VerifyJoin(ticket, Joiner, Convert.ToBase64String(damaged)));
        Assert.False(RoomInviteCrypto.VerifyJoin(ticket, Joiner, null));
        Assert.False(RoomInviteCrypto.VerifyJoin(ticket, Joiner, "not base64"));
        Assert.False(RoomInviteCrypto.VerifyJoin("AAAA", Joiner, proof));
        Assert.False(RoomInviteCrypto.VerifyJoin(ticket, Guid.Empty, proof));
    }

    [Fact]
    public void The_signed_list_covers_members_invitations_and_removed_accounts()
    {
        var ticket = RoomInviteCrypto.Ticket(RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!);
        var removed = Guid.NewGuid();
        var list = Sign(1, [Owner], [ticket], [removed]);

        Assert.True(RoomMemberListCrypto.Verify(OwnerIdentity.PublicKey, Room, Owner, list));
        Assert.Equal([ticket], list.Tickets);
        Assert.Equal([removed], list.Excluded);

        // Changing any part breaks the signature.
        var otherTicket = RoomInviteCrypto.Ticket(RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!);
        Assert.False(RoomMemberListCrypto.Verify(OwnerIdentity.PublicKey, Room, Owner, list with { Tickets = [otherTicket] }));
        Assert.False(RoomMemberListCrypto.Verify(OwnerIdentity.PublicKey, Room, Owner, list with { Tickets = [] }));
        Assert.False(RoomMemberListCrypto.Verify(OwnerIdentity.PublicKey, Room, Owner, list with { Excluded = [] }));
        Assert.False(RoomMemberListCrypto.Verify(OwnerIdentity.PublicKey, Room, Owner, list with { MemberIds = [Owner, Joiner] }));
        Assert.False(RoomMemberListCrypto.Verify(OwnerIdentity.PublicKey, Guid.NewGuid(), Owner, list));
        Assert.False(RoomMemberListCrypto.Verify(AccountIdentityCrypto.Generate().PublicKey, Room, Owner, list));
    }

    [Fact]
    public void Members_are_who_the_list_names_and_who_proved_the_code_without_the_removed()
    {
        var secret = RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!;
        var ticket = RoomInviteCrypto.Ticket(secret);
        var named = Guid.NewGuid();
        var removed = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var list = Sign(3, [Owner, named], [ticket], [removed]);
        RoomJoinProofDto[] joins =
        [
            new(Joiner, ticket, RoomInviteCrypto.ProveJoin(secret, Joiner)),

            // Removed by the owner: still knows the code, does not count.
            new(removed, ticket, RoomInviteCrypto.ProveJoin(secret, removed)),

            // Added by the server with somebody else's proof.
            new(stranger, ticket, RoomInviteCrypto.ProveJoin(secret, Joiner))
        ];

        var members = RoomMemberListCrypto.EffectiveMembers(list, joins);

        Assert.Equal(new HashSet<Guid> { Owner, named, Joiner }, members.ToHashSet());
    }

    [Fact]
    public void A_proof_for_an_invitation_the_list_no_longer_names_does_not_count()
    {
        var old = RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!;
        var current = RoomInviteCrypto.Ticket(RoomInviteCrypto.Parse(RoomInviteCrypto.NewCode())!);
        var list = Sign(2, [Owner], [current], []);

        var members = RoomMemberListCrypto.EffectiveMembers(
            list,
            [new RoomJoinProofDto(Joiner, RoomInviteCrypto.Ticket(old), RoomInviteCrypto.ProveJoin(old, Joiner))]);

        Assert.DoesNotContain(Joiner, members);
    }

    [Fact]
    public void The_owner_is_never_removed_and_nobody_is_both_member_and_removed()
    {
        var list = Sign(1, [Owner, Joiner], [], [Owner, Joiner, Guid.Empty]);

        Assert.Empty(list.Excluded);
        Assert.True(RoomMemberListCrypto.Verify(OwnerIdentity.PublicKey, Room, Owner, list));
    }

    private static SignedMemberListDto Sign(long version, Guid[] members, string[] tickets, Guid[] excluded) =>
        RoomMemberListCrypto.Sign(OwnerIdentity.PrivateKey, Room, Owner, version, DateTimeOffset.UtcNow, members, tickets, excluded);
}
