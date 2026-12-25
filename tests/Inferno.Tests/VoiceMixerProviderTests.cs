using Concentus;
using Concentus.Enums;
using Inferno.Client.Services;
using Inferno.Shared.Crypto;
using Inferno.Shared.Voice;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Drives the jitter buffer the way the audio device does: one packet arrives
/// and one frame is played every 20 ms.
/// </summary>
public sealed class VoiceMixerProviderTests
{
    private static readonly Guid Speaker = Guid.NewGuid();

    [Fact]
    public void Speech_Continues_After_The_Senders_Keep_Alive_Took_A_Sequence_Number()
    {
        using var mixer = new VoiceMixerProvider();
        var frames = EncodeTone(250);

        // The sender's keep-alive, every 4 s, draws from the same counter as
        // its audio frames: number 1100 never carries audio.
        var audible = Play(mixer, frames, firstSequence: 1000, skipped: [1100]);

        // Before the hole and, above all, after it.
        Assert.True(audible[..95].Count(frame => frame) >= 90, "audio before the hole");
        Assert.True(audible[110..].Count(frame => frame) >= 135, "audio after the hole");
    }

    [Fact]
    public void Speech_Recovers_After_A_Burst_Of_Lost_Packets()
    {
        using var mixer = new VoiceMixerProvider();
        var frames = EncodeTone(250);

        var audible = Play(mixer, frames, firstSequence: 5000, skipped: [5100, 5101, 5102, 5103]);

        // A short gap is expected; staying silent for the rest is not.
        Assert.True(audible[120..].Count(frame => frame) >= 120, "audio after the lost burst");
    }

    [Fact]
    public void A_Late_Duplicate_Of_A_Played_Packet_Does_Not_Stall_The_Next_Utterance()
    {
        using var mixer = new VoiceMixerProvider();
        var frames = EncodeTone(120);

        var audible = Play(mixer, frames[..50], firstSequence: 100, skipped: []);
        Assert.True(audible.Count(frame => frame) >= 45);

        // A packet from the past arrives again while the speaker pauses.
        mixer.AddPacket(Speaker, 120, frames[20]);
        Drain(mixer, 20);

        var next = Play(mixer, frames[50..], firstSequence: 400, skipped: []);
        Assert.True(next.Count(frame => frame) >= 60, "audio of the next utterance");
    }

    [Fact]
    public void A_Keep_Alive_Reported_By_The_Relay_Is_Skipped_Without_Concealment()
    {
        using var mixer = new VoiceMixerProvider();
        var frames = EncodeTone(200);
        var output = new float[VoiceProtocol.FrameSamples];
        var sequence = 1000L;
        var controlCount = 7;
        var depths = new List<int>();
        for (var index = 0; index < frames.Count; index++)
        {
            if (index == 100)
            {
                // The keep-alive takes number 1100; the relay counts it.
                sequence++;
                controlCount++;
            }

            mixer.AddPacket(Speaker, sequence++, frames[index], controlCount);
            mixer.ReadBytes(output);
            depths.Add(mixer.BufferedFrames(Speaker));
        }

        Assert.Equal(0, mixer.ConcealedFrames);
        // No frame of latency was added by the hole.
        Assert.True(depths[^1] <= depths[90], $"depth before {depths[90]}, after {depths[^1]}");
    }

    [Fact]
    public void Two_Frames_Swapped_On_The_Way_Are_Both_Played()
    {
        using var mixer = new VoiceMixerProvider();
        var frames = EncodeTone(60);
        var output = new float[VoiceProtocol.FrameSamples];
        for (var index = 0; index < frames.Count; index++)
        {
            // 30 and 31 arrive in the wrong order, inside the buffer.
            var position = index switch { 30 => 31, 31 => 30, _ => index };
            mixer.AddPacket(Speaker, 500 + position, frames[position], 3);
            mixer.ReadBytes(output);
        }

        Assert.Equal(0, mixer.ConcealedFrames);
    }

    [Fact]
    public void A_Lost_Frame_Is_Concealed_And_Speech_Goes_On()
    {
        using var mixer = new VoiceMixerProvider();
        var frames = EncodeTone(150);
        var output = new float[VoiceProtocol.FrameSamples];
        var audible = new List<bool>();
        for (var index = 0; index < frames.Count; index++)
        {
            if (index != 70)
            {
                mixer.AddPacket(Speaker, 2000 + index, frames[index], 5);
            }

            mixer.ReadBytes(output);
            audible.Add(output.Any(sample => MathF.Abs(sample) > 0.01f));
        }

        Assert.Equal(1, mixer.ConcealedFrames);
        Assert.True(audible[75..].Count(frame => frame) >= 70, "audio after the loss");
    }

    [Fact]
    public void Frames_Piled_Up_After_A_Stall_Are_Worked_Off()
    {
        using var mixer = new VoiceMixerProvider();
        var frames = EncodeTone(400);
        var output = new float[VoiceProtocol.FrameSamples];
        var next = 0;
        for (; next < 50; next++)
        {
            mixer.AddPacket(Speaker, 9000 + next, frames[next], 1);
            mixer.ReadBytes(output);
        }

        // The network stalls for 160 ms; then everything arrives at once.
        for (var tick = 0; tick < 8; tick++)
        {
            mixer.ReadBytes(output);
        }

        for (var burst = 0; burst < 10; burst++, next++)
        {
            mixer.AddPacket(Speaker, 9000 + next, frames[next], 1);
        }

        for (; next < frames.Count; next++)
        {
            mixer.AddPacket(Speaker, 9000 + next, frames[next], 1);
            mixer.ReadBytes(output);
        }

        Assert.True(mixer.DroppedFrames > 0);
        Assert.True(
            mixer.BufferedFrames(Speaker) <= VoiceMixerProvider.HighDepth,
            $"still {mixer.BufferedFrames(Speaker)} frames queued");
    }

    [Fact]
    public void A_Speaker_Removed_While_Playing_Leaves_The_Mixer_Working()
    {
        using var mixer = new VoiceMixerProvider();
        var frames = EncodeTone(40);
        var output = new float[VoiceProtocol.FrameSamples];
        for (var index = 0; index < 20; index++)
        {
            mixer.AddPacket(Speaker, 100 + index, frames[index], 0);
            mixer.ReadBytes(output);
        }

        // The decoder goes away on the audio thread with the next frame.
        mixer.RemoveSender(Speaker);
        mixer.ReadBytes(output);
        Assert.Equal(0, mixer.BufferedFrames(Speaker));

        var audible = Play(mixer, frames[20..], firstSequence: 400, skipped: []);
        Assert.True(audible.Count(frame => frame) >= 15);
    }

    /// <summary>
    /// Returns, per played frame, whether it carried sound. Sequence numbers
    /// in <paramref name="skipped"/> are consumed without audio.
    /// </summary>
    private static bool[] Play(
        VoiceMixerProvider mixer,
        IReadOnlyList<byte[]> frames,
        long firstSequence,
        long[] skipped)
    {
        var audible = new bool[frames.Count];
        var output = new float[VoiceProtocol.FrameSamples];
        var sequence = firstSequence;
        for (var index = 0; index < frames.Count; index++)
        {
            while (skipped.Contains(sequence))
            {
                sequence++;
            }

            mixer.AddPacket(Speaker, sequence++, frames[index]);
            mixer.ReadBytes(output);
            audible[index] = output.Any(sample => MathF.Abs(sample) > 0.01f);
        }

        return audible;
    }

    private static void Drain(VoiceMixerProvider mixer, int frames)
    {
        var output = new float[VoiceProtocol.FrameSamples];
        for (var index = 0; index < frames; index++)
        {
            mixer.ReadBytes(output);
        }
    }

    private static List<byte[]> EncodeTone(int frames)
    {
        using var encoder = OpusCodecFactory.CreateEncoder(
            VoiceProtocol.SampleRate,
            1,
            OpusApplication.OPUS_APPLICATION_VOIP);
        var pcm = new short[VoiceProtocol.FrameSamples];
        var buffer = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        var result = new List<byte[]>(frames);
        for (var frame = 0; frame < frames; frame++)
        {
            for (var sample = 0; sample < pcm.Length; sample++)
            {
                var time = (frame * pcm.Length + sample) / (double)VoiceProtocol.SampleRate;
                pcm[sample] = (short)(Math.Sin(2 * Math.PI * 440 * time) * 12_000);
            }

            var encoded = encoder.Encode(pcm, pcm.Length, buffer, buffer.Length);
            result.Add(buffer.AsSpan(0, encoded).ToArray());
        }

        return result;
    }
}
