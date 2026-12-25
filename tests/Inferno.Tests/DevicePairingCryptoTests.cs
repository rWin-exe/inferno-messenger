using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class DevicePairingCryptoTests
{
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid Session = Guid.NewGuid();
    private static readonly Guid Holder = Guid.NewGuid();
    private static readonly Guid Fresh = Guid.NewGuid();

    private static DevicePairingView View(byte[] holderRandom, byte[] newRandom) => new(
        User,
        Session,
        Holder,
        "holder-key",
        "holder-signing-key",
        "holder-kem-key",
        Fresh,
        "new-key",
        "new-signing-key",
        "new-kem-key",
        "identity-key",
        DevicePairingCrypto.Commit(holderRandom, Session, Holder),
        holderRandom,
        newRandom);

    [Fact]
    public void Both_Sides_With_The_Same_View_Show_The_Same_Six_Digits()
    {
        var holderRandom = DevicePairingCrypto.NewRandom();
        var newRandom = DevicePairingCrypto.NewRandom();

        var onHolder = DevicePairingCrypto.Code(View(holderRandom, newRandom));
        var onNewDevice = DevicePairingCrypto.Code(View([.. holderRandom], [.. newRandom]));

        Assert.Equal(onHolder, onNewDevice);
        Assert.Matches("^[0-9]{6}$", onHolder);
        Assert.Equal($"{onHolder[..3]} {onHolder[3..]}", DevicePairingCrypto.FormatCode(onHolder));
    }

    [Fact]
    public void Any_Difference_In_What_The_Sides_Believe_Changes_The_Code()
    {
        var holderRandom = DevicePairingCrypto.NewRandom();
        var newRandom = DevicePairingCrypto.NewRandom();
        var view = View(holderRandom, newRandom);
        DevicePairingView[] others =
        [
            view with { NewPublicKey = "other-key" },
            view with { NewSigningPublicKey = "other-signing-key" },
            view with { HolderPublicKey = "other-key" },
            view with { HolderSigningPublicKey = "other-signing-key" },
            view with { IdentityPublicKey = "other-identity" },
            view with { NewDeviceId = Guid.NewGuid() },
            view with { HolderDeviceId = Guid.NewGuid() },
            view with { UserId = Guid.NewGuid() },
            view with { SessionId = Guid.NewGuid() },
            view with { NewRandom = DevicePairingCrypto.NewRandom() },
            view with { HolderRandom = DevicePairingCrypto.NewRandom() },
            // Fields must not run into each other.
            view with { NewPublicKey = "new-keynew", NewSigningPublicKey = "-signing-key" }
        ];

        var code = DevicePairingCrypto.Code(view);
        var same = others.Count(other => DevicePairingCrypto.Code(other) == code);

        // Six digits: a chance hit among twelve is possible, two are not.
        Assert.InRange(same, 0, 1);
    }

    [Fact]
    public void A_Commitment_Holds_Only_For_Its_Random_Value_Session_And_Device()
    {
        var random = DevicePairingCrypto.NewRandom();
        var commit = DevicePairingCrypto.Commit(random, Session, Holder);

        Assert.True(DevicePairingCrypto.IsCommitTo(commit, random, Session, Holder));
        Assert.False(DevicePairingCrypto.IsCommitTo(commit, DevicePairingCrypto.NewRandom(), Session, Holder));
        Assert.False(DevicePairingCrypto.IsCommitTo(commit, random, Guid.NewGuid(), Holder));
        Assert.False(DevicePairingCrypto.IsCommitTo(commit, random, Session, Guid.NewGuid()));
        Assert.False(DevicePairingCrypto.IsCommitTo(commit, random.AsSpan(0, 16), Session, Holder));
        Assert.False(DevicePairingCrypto.IsCommitTo("not base64!", random, Session, Holder));
        Assert.False(DevicePairingCrypto.IsCommitTo(null, random, Session, Holder));
    }

    [Fact]
    public void The_Qr_Text_Carries_The_Device_Its_Key_Hash_And_The_Secret()
    {
        var secret = DevicePairingCrypto.NewQrSecret();
        var text = DevicePairingCrypto.QrText(User, Fresh, "new-key", "new-signing-key", "new-kem-key", secret);

        var read = DevicePairingCrypto.ParseQr($"  {text}\n");

        Assert.NotNull(read);
        Assert.Equal(User, read.UserId);
        Assert.Equal(Fresh, read.DeviceId);
        Assert.Equal(DevicePairingCrypto.KeyHash(User, Fresh, "new-key", "new-signing-key", "new-kem-key"), read.KeyHash);
        Assert.Equal(secret, read.Secret);
        Assert.NotEqual(read.KeyHash, DevicePairingCrypto.KeyHash(User, Fresh, "other-key", "new-signing-key", "new-kem-key"));
        Assert.NotEqual(read.KeyHash, DevicePairingCrypto.KeyHash(User, Fresh, "new-key", "new-signing-key", "other-kem-key"));

        // Only characters of the QR alphanumeric mode: version 5 at most
        // (37 modules plus the quiet zone of four on each side).
        Assert.Matches("^[A-Z2-7:]+$", text);
        var modules = Inferno.Client.Controls.QrCodeView.Encode(text);
        Assert.NotNull(modules);
        Assert.InRange(modules.GetLength(0), 21 + 8, 37 + 8);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.org/")]
    [InlineData("INFERNO-DEVICE:2:00000000000000000000000000000000:00000000000000000000000000000000:a:b")]
    [InlineData("INFERNO-DEVICE:1:nope:00000000000000000000000000000000:a:b")]
    [InlineData("INFERNO-DEVICE:1:00000000000000000000000000000000:00000000000000000000000000000000:AAAA:AAAA")]
    public void Other_Texts_Are_Not_Read_As_A_Device_Code(string? text)
    {
        Assert.Null(DevicePairingCrypto.ParseQr(text));
    }

    [Fact]
    public void The_Transfer_Proof_Needs_The_Secret_And_Binds_Who_Hands_Over_What()
    {
        var secret = DevicePairingCrypto.NewQrSecret();
        var proof = DevicePairingCrypto.TransferProof(secret, User, Holder, Fresh, "identity-key");

        Assert.True(DevicePairingCrypto.IsTransferProof(proof, secret, User, Holder, Fresh, "identity-key"));
        Assert.False(DevicePairingCrypto.IsTransferProof(proof, DevicePairingCrypto.NewQrSecret(), User, Holder, Fresh, "identity-key"));
        Assert.False(DevicePairingCrypto.IsTransferProof(proof, secret, User, Guid.NewGuid(), Fresh, "identity-key"));
        Assert.False(DevicePairingCrypto.IsTransferProof(proof, secret, User, Holder, Guid.NewGuid(), "identity-key"));
        Assert.False(DevicePairingCrypto.IsTransferProof(proof, secret, User, Holder, Fresh, "other-identity"));
        Assert.False(DevicePairingCrypto.IsTransferProof(null, secret, User, Holder, Fresh, "identity-key"));
        Assert.False(DevicePairingCrypto.IsTransferProof("not base64!", secret, User, Holder, Fresh, "identity-key"));
    }
}
