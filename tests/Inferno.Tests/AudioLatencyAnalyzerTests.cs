using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class AudioLatencyAnalyzerTests
{
    [Fact]
    public void DetectsToneOnset_RelativeToPlaybackStart()
    {
        const int sampleRate = 48_000;
        var samples = new float[sampleRate];
        var playbackStart = 0.2;
        var onset = (int)(sampleRate * (playbackStart + 0.05));
        for (var index = onset; index < onset + sampleRate / 10; index++)
        {
            samples[index] = (float)(Math.Sin(2 * Math.PI * 1000 * index / sampleRate) * 0.45);
        }

        var result = AudioLatencyAnalyzer.Analyze(samples, sampleRate, playbackStart);

        Assert.True(result.Success);
        Assert.NotNull(result.LatencyMs);
        Assert.InRange(result.LatencyMs!.Value, 30, 90);
        Assert.True(result.PeakLevel > 0.3);
    }

    [Fact]
    public void ReturnsFailure_WhenNoToneIsPresent()
    {
        var samples = new float[48_000];

        var result = AudioLatencyAnalyzer.Analyze(samples, 48_000, 0.2);

        Assert.False(result.Success);
        Assert.Contains("Kein Testton", result.Message);
    }
}
