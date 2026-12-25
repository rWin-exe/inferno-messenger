using Inferno.Client.Models;
using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class ScreenCaptureServiceTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public void A_shared_window_is_not_cropped_again()
    {
        var options = new ScreenCaptureOptions(5, 1280, new ScreenCaptureRegion(160, 95, 1280, 810), "Inferno", X11WindowId: 42);

        // FFmpeg delivers the window alone; cropping its old screen position
        // out of that would cut it apart.
        Assert.Equal("scale=1280:-2", ScreenCaptureService.BuildVideoFilter(options, capturesWindow: true));

        // Without a window id (Windows, older FFmpeg) the rectangle is cut
        // out of the whole screen as before.
        Assert.Equal("crop=1280:810:160:95,scale=1280:-2", ScreenCaptureService.BuildVideoFilter(options));
    }

    [Fact]
    public async Task The_mjpeg_stream_is_split_into_whole_images()
    {
        byte[] first = [0xFF, 0xD8, 1, 2, 0xFF, 0x00, 3, 0xFF, 0xD9];
        byte[] second = [0xFF, 0xD8, 9, 0xFF, 0xD9];
        byte[] stream = [7, 7, .. first, 0, .. second, 0xFF, 0xD8, 5];

        // One byte per read: markers that straddle two reads still count.
        var frames = new List<byte[]>();
        var count = await ScreenCaptureService.ReadFramesAsync(
            new TrickleStream(stream),
            frames.Add,
            CancellationToken.None);

        Assert.Equal(2, count);
        Assert.Equal(first, frames[0]);
        Assert.Equal(second, frames[1]);
    }

    [Fact]
    public void Only_the_exact_window_counts_as_visible()
    {
        const string output = "2097178\n20971780\n 8388620 \n";

        Assert.True(WindowCaptureService.ContainsWindowId(output, 2097178));
        Assert.True(WindowCaptureService.ContainsWindowId(output, 8388620));
        Assert.False(WindowCaptureService.ContainsWindowId(output, 209717));
        Assert.False(WindowCaptureService.ContainsWindowId(string.Empty, 2097178));
    }

    [Fact]
    public void Window_geometry_is_read_from_the_xdotool_shell_output()
    {
        var values = WindowCaptureService.ParseShellVariables("WINDOW=2097178\nX=700\nY=400\nWIDTH=1280\nHEIGHT=810\nSCREEN=0\n");

        Assert.Equal(1280, values["WIDTH"]);
        Assert.Equal(810, values["HEIGHT"]);
        Assert.Equal(700, values["X"]);
        Assert.False(values.ContainsKey("SCREEN"));
    }

    [Fact]
    public void A_window_that_cannot_be_read_is_tried_again_less_and_less_often()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), ScreenCaptureService.RetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(3), ScreenCaptureService.RetryDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(5), ScreenCaptureService.RetryDelay(40));

        // Retried for a few minutes before the share ends.
        var total = Enumerable.Range(1, ScreenCaptureService.MaxBlindRestarts - 1)
            .Aggregate(TimeSpan.Zero, (sum, attempt) => sum + ScreenCaptureService.RetryDelay(attempt));
        Assert.InRange(total, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task A_paused_share_sends_its_last_frame_now_and_then_and_reports_the_pause_once()
    {
        var clock = new TimestampClock();
        var sent = new List<byte>();
        var uploaded = new SemaphoreSlim(0);
        await using var uploader = new LatestFrameUploader(
            (frame, _) =>
            {
                lock (sent)
                {
                    sent.Add(frame[0]);
                }

                uploaded.Release();
                return Task.CompletedTask;
            },
            maxConsecutiveFailures: 5);
        var pauses = new List<string?>();
        var relay = new ScreenCaptureService.FrameRelay(uploader, pauses.Add, clock);

        relay.Offer([1]);
        Assert.True(await uploaded.WaitAsync(Wait));

        // Hidden window: nothing new to send yet.
        relay.Pause("hidden");
        relay.Pause("hidden");
        relay.KeepAlive();
        clock.Advance(ScreenCaptureService.KeepAliveInterval - TimeSpan.FromMilliseconds(1));
        relay.KeepAlive();
        Assert.False(await uploaded.WaitAsync(TimeSpan.FromMilliseconds(200)));

        // Before the server's 12 s, the last picture goes out again.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        relay.KeepAlive();
        Assert.True(await uploaded.WaitAsync(Wait));
        relay.KeepAlive();
        Assert.False(await uploaded.WaitAsync(TimeSpan.FromMilliseconds(200)));

        // The window is captured again.
        relay.Offer([2]);
        Assert.True(await uploaded.WaitAsync(Wait));

        lock (sent)
        {
            Assert.Equal([1, 1, 2], sent);
        }

        Assert.Equal(["hidden", null], pauses);
    }

    /// <summary>Returns one byte per read.</summary>
    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length || count == 0)
            {
                return 0;
            }

            buffer[offset] = data[_position++];
            return 1;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Timestamps that only move when the test moves them.</summary>
    private sealed class TimestampClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
