using System.Security.Cryptography;
using Inferno.Shared.Voice;
using Xunit;

namespace Inferno.Tests;

public sealed class VoiceLossCounterTests
{
    private static readonly Guid Speaker = Guid.NewGuid();

    [Fact]
    public void A_Keep_Alive_Between_Two_Frames_Is_Not_A_Lost_Packet()
    {
        var counter = new VoiceLossCounter();

        Assert.Equal(0, counter.Register(Speaker, 100, controlCount: 3));
        // Number 101 went to a keep-alive; the relay counted it.
        Assert.Equal(0, counter.Register(Speaker, 102, controlCount: 4));
        Assert.Equal(0, counter.Lost);
    }

    [Fact]
    public void Silence_With_Several_Keep_Alives_Is_Not_Loss()
    {
        var counter = new VoiceLossCounter();
        counter.Register(Speaker, 100, controlCount: 250);

        // Ten seconds of silence: three keep-alives, counter wraps at 256.
        Assert.Equal(0, counter.Register(Speaker, 104, controlCount: 253 % 256));
        counter.Register(Speaker, 105, controlCount: 253);
        Assert.Equal(0, counter.Register(Speaker, 109, controlCount: (253 + 3) % 256));
        Assert.Equal(0, counter.Lost);
    }

    [Fact]
    public void Real_Loss_Is_Still_Counted()
    {
        var counter = new VoiceLossCounter();
        counter.Register(Speaker, 100, controlCount: 0);

        // 101 and 102 were audio frames that never arrived.
        Assert.Equal(2, counter.Register(Speaker, 103, controlCount: 0));
        // A keep-alive and a lost frame.
        Assert.Equal(1, counter.Register(Speaker, 106, controlCount: 1));
        Assert.Equal(3, counter.Lost);
    }

    [Fact]
    public void An_Older_Relay_Without_The_Count_Keeps_The_Previous_Behaviour()
    {
        var counter = new VoiceLossCounter();
        counter.Register(Speaker, 100, controlCount: 0);

        Assert.Equal(1, counter.Register(Speaker, 102, controlCount: 0));
    }

    [Fact]
    public void A_Late_Packet_Does_Not_Move_The_Reference_Back()
    {
        var counter = new VoiceLossCounter();
        counter.Register(Speaker, 100, controlCount: 0);
        counter.Register(Speaker, 102, controlCount: 0);

        // 101 arrives late: it was counted as lost and must not make 103
        // look like another gap.
        Assert.Equal(0, counter.Register(Speaker, 101, controlCount: 0));
        Assert.Equal(0, counter.Register(Speaker, 103, controlCount: 0));
        Assert.Equal(1, counter.Lost);
    }

    [Fact]
    public void The_Control_Count_Has_A_Header_Byte_Of_Its_Own()
    {
        // It used to share the flags with the "from the server" bit; now it
        // is a byte of the relay's header, next to the speaker and the
        // sequence, and touches neither.
        var key = VoiceProtocol.DeriveKeys(RandomNumberGenerator.GetBytes(VoiceProtocol.KeySize)).RelayToClient;
        VoiceRelayHeader Relayed(byte controlCount, long sequence)
        {
            var datagram = VoiceProtocol.SealRelayPacket(VoicePacketType.Audio, controlCount, 0x0102, sequence, [1], key);
            Assert.True(VoiceProtocol.TryOpenRelayPacket(datagram, key, out var header, out _));
            return header;
        }

        var first = Relayed(255, 100);
        Assert.Equal(new VoiceRelayHeader(VoicePacketType.Audio, 255, 0x0102, 100), first);

        // A keep-alive took number 101 and the count went on to 256, which
        // the byte carries as 0: still no loss.
        var second = Relayed(unchecked((byte)256), 102);
        Assert.Equal(new VoiceRelayHeader(VoicePacketType.Audio, 0, 0x0102, 102), second);

        var counter = new VoiceLossCounter();
        Assert.Equal(0, counter.Register(Speaker, first.Sequence, first.ControlCount));
        Assert.Equal(0, counter.Register(Speaker, second.Sequence, second.ControlCount));
        Assert.Equal(0, counter.Lost);
    }
}
