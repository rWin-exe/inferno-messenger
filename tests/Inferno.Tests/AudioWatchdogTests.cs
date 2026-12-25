using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class AudioWatchdogTests
{
    private const long Stall = AudioWatchdog.StallMilliseconds;

    [Fact]
    public void Devices_that_keep_calling_back_are_left_alone()
    {
        var watchdog = new AudioWatchdog();
        watchdog.Reset(0);

        for (long now = 10; now < 60_000; now += 10)
        {
            watchdog.CaptureAlive(now);
            watchdog.PlaybackAlive(now);
            Assert.Equal(AudioDeviceKind.None, watchdog.Due(now));
        }
    }

    [Fact]
    public void A_device_that_stops_calling_back_is_due_after_the_stall_period()
    {
        var watchdog = new AudioWatchdog();
        watchdog.Reset(0);
        watchdog.PlaybackAlive(Stall);

        Assert.Equal(AudioDeviceKind.None, watchdog.Due(Stall));
        Assert.Equal(AudioDeviceKind.Capture, watchdog.Due(Stall + 1));

        watchdog.PlaybackAlive(Stall + 1);
        Assert.Equal(AudioDeviceKind.Capture | AudioDeviceKind.Playback, watchdog.Due(2 * Stall + 2));
    }

    [Fact]
    public void Attempts_on_a_device_that_stays_silent_back_off()
    {
        var watchdog = new AudioWatchdog();
        watchdog.Reset(0);
        long now = Stall + 1;
        var gaps = new List<long>();
        long? last = null;

        while (gaps.Count < 7)
        {
            if (watchdog.Due(now).HasFlag(AudioDeviceKind.Capture))
            {
                if (last is { } previous)
                {
                    gaps.Add(now - previous);
                }

                last = now;
                watchdog.Attempted(AudioDeviceKind.Capture, now);
            }

            watchdog.PlaybackAlive(now);
            now += 100;
        }

        // Stall period plus 1, 2, 4, 8 and then at most 15 seconds.
        Assert.Equal(
            [Stall + 1_000, Stall + 2_000, Stall + 4_000, Stall + 8_000, Stall + 15_000, Stall + 15_000, Stall + 15_000],
            gaps.Select(gap => (gap + 99) / 100 * 100));
        Assert.Equal(8, watchdog.Failures(AudioDeviceKind.Capture));
        Assert.Equal(0, watchdog.Failures(AudioDeviceKind.Playback));
    }

    [Fact]
    public void A_device_that_calls_back_after_an_attempt_starts_over()
    {
        var watchdog = new AudioWatchdog();
        watchdog.Reset(0);
        watchdog.Attempted(AudioDeviceKind.Playback, Stall + 1);
        watchdog.Attempted(AudioDeviceKind.Playback, 3 * Stall);
        Assert.Equal(2, watchdog.Failures(AudioDeviceKind.Playback));

        // The reopened device works.
        watchdog.PlaybackAlive(3 * Stall + 20);
        watchdog.CaptureAlive(3 * Stall + 20);
        Assert.Equal(AudioDeviceKind.None, watchdog.Due(3 * Stall + 30));
        Assert.Equal(0, watchdog.Failures(AudioDeviceKind.Playback));

        // Lost again later: due after the stall period, without a long wait.
        watchdog.CaptureAlive(5 * Stall);
        Assert.Equal(AudioDeviceKind.Playback, watchdog.Due(4 * Stall + 21));
    }

    [Fact]
    public void Without_a_choice_or_with_a_missing_device_the_system_default_is_opened()
    {
        AudioDeviceOption[] options =
        [
            new("Lautsprecher", true, 1),
            new("USB-Headset", false, 2)
        ];

        Assert.Null(AudioDeviceService.Resolve(options, null));
        Assert.Null(AudioDeviceService.Resolve(options, " "));
        Assert.Null(AudioDeviceService.Resolve(options, "Bluetooth-Headset"));
        Assert.Null(AudioDeviceService.Resolve([], "USB-Headset"));

        var chosen = AudioDeviceService.Resolve(options, "usb-headset");
        Assert.NotNull(chosen);
        Assert.Equal("USB-Headset", chosen.Value.Name);
        Assert.Equal(2, chosen.Value.Id);
    }
}

public sealed class AudioDeviceNoticeTextTests
{
    [Fact]
    public void Notices_name_the_device_or_the_system_default()
    {
        Assert.Equal(
            "Mikrofon neu geöffnet: USB-Headset",
            Inferno.Client.ViewModels.ShellViewModel.DescribeAudioDeviceNotice(
                new AudioDeviceNotice(AudioDeviceKind.Capture, true, "USB-Headset")));
        Assert.Equal(
            "Audioausgabe neu geöffnet: Systemstandard",
            Inferno.Client.ViewModels.ShellViewModel.DescribeAudioDeviceNotice(
                new AudioDeviceNotice(AudioDeviceKind.Playback, true, null)));
        Assert.Equal(
            "Mikrofon nicht verfügbar. Inferno versucht es weiter.",
            Inferno.Client.ViewModels.ShellViewModel.DescribeAudioDeviceNotice(
                new AudioDeviceNotice(AudioDeviceKind.Capture, false, null)));
    }
}
