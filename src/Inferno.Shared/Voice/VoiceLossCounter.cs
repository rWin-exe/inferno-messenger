namespace Inferno.Shared.Voice;

/// <summary>
/// Counts audio frames lost on the way from each speaker. The speaker's
/// keep-alives draw from the same sequence counter as its audio, so a gap in
/// the audio sequence is not by itself a loss: the relay reports how many
/// control packets it accepted from the speaker
/// (<see cref="VoiceRelayHeader.ControlCount"/>), and those are subtracted.
/// Before, every keep-alive during speech showed up as a lost packet.
/// </summary>
/// <remarks>Not thread-safe.</remarks>
public sealed class VoiceLossCounter
{
    /// <summary>Larger gaps are a restart or a long pause, not loss.</summary>
    public const int MaxCountedGap = 100;

    private readonly Dictionary<Guid, (long Sequence, int ControlCount)> _last = [];

    public int Lost { get; private set; }

    /// <summary>Registers an audio frame and returns the frames newly counted as lost.</summary>
    public int Register(Guid senderId, long senderSequence, int controlCount)
    {
        if (!_last.TryGetValue(senderId, out var last))
        {
            _last[senderId] = (senderSequence, controlCount);
            return 0;
        }

        if (senderSequence <= last.Sequence)
        {
            // Late or duplicated: it was already counted as lost (or seen),
            // and must not become the reference for the next gap.
            return 0;
        }

        _last[senderId] = (senderSequence, controlCount);
        var gap = senderSequence - last.Sequence - 1;
        if (gap is <= 0 or >= MaxCountedGap)
        {
            return 0;
        }

        var controlPackets = (controlCount - last.ControlCount) & 0xFF;
        var lost = (int)Math.Max(0, gap - controlPackets);
        Lost += lost;
        return lost;
    }

    public void Clear()
    {
        _last.Clear();
        Lost = 0;
    }
}
