using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class AppSettingsTests
{
    [Fact]
    public void Damaged_audio_levels_are_clamped_or_reset_when_set()
    {
        var settings = new AppSettings
        {
            InputGain = 50,
            VadThreshold = -1,
            OutputVolume = double.NaN,
            NotificationDisplaySeconds = 99
        };

        Assert.Equal(3.0, settings.InputGain);
        Assert.Equal(0.002, settings.VadThreshold);
        Assert.Equal(1.0, settings.OutputVolume);
        Assert.Equal(10, settings.NotificationDisplaySeconds);
    }

    [Fact]
    public void Valid_levels_and_the_clone_are_kept_as_they_are()
    {
        var settings = new AppSettings { InputGain = 1.5, VadThreshold = 0.05, OutputVolume = 0.4 };

        var clone = settings.Clone();

        Assert.Equal((1.5, 0.05, 0.4), (clone.InputGain, clone.VadThreshold, clone.OutputVolume));
    }
}
