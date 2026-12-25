using Inferno.Client.Localization;

namespace Inferno.Client.Services;

public sealed record AudioLatencyResult(
    bool Success,
    double? LatencyMs,
    double PeakLevel,
    string Message);

public static class AudioLatencyAnalyzer
{
    /// <summary>
    /// Finds the first sustained tone after the capture start and relates it to
    /// the playback start offset. Both timelines use the same capture clock.
    /// </summary>
    public static AudioLatencyResult Analyze(
        ReadOnlySpan<float> samples,
        int sampleRate,
        double playbackStartSeconds)
    {
        if (sampleRate <= 0 || samples.Length < sampleRate / 4)
        {
            return new AudioLatencyResult(false, null, 0, AppLocalization.Translate("Zu wenig Audio aufgenommen."));
        }

        var ambientWindow = Math.Min(samples.Length, sampleRate / 20);
        var ambientRms = Rms(samples[..ambientWindow]);
        var threshold = Math.Max(0.008, ambientRms * 2.5);

        var window = Math.Max(64, sampleRate / 100);
        var onset = -1;
        for (var index = 0; index + window <= samples.Length; index += window / 2)
        {
            if (Rms(samples.Slice(index, window)) >= threshold)
            {
                onset = index;
                break;
            }
        }

        var peak = 0d;
        foreach (var sample in samples)
        {
            peak = Math.Max(peak, Math.Abs(sample));
        }

        if (onset < 0)
        {
            return new AudioLatencyResult(
                false,
                null,
                peak,
                AppLocalization.Translate("Kein Testton erkannt. Prüfe Lautsprecher, Mikrofon und die Lautstärke."));
        }

        var onsetSeconds = onset / (double)sampleRate;
        var latencyMs = (onsetSeconds - playbackStartSeconds) * 1000d;
        if (latencyMs < 0 || latencyMs > 5000)
        {
            return new AudioLatencyResult(false, null, peak, AppLocalization.Translate("Die Messung war nicht plausibel."));
        }

        return new AudioLatencyResult(
            true,
            latencyMs,
            peak,
            AppLocalization.Format("Lokale Audio-Latenz: {0:0} ms", latencyMs));
    }

    private static double Rms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
        {
            return 0;
        }

        double sum = 0;
        foreach (var sample in samples)
        {
            sum += sample * sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }
}
