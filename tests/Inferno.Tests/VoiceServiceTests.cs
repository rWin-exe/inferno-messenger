using Inferno.Client.Services;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Xunit;
using static Inferno.Tests.VoiceE2eeManagerTests;

namespace Inferno.Tests;

/// <summary>
/// What <see cref="VoiceService"/> does in a call, without a sound card and
/// without the network: devices from <see cref="FakeAudioEngine"/> (the
/// engine seam of <see cref="AudioDeviceService"/>), datagrams through the
/// server's relay engine in memory (<see cref="MemoryVoiceRelay"/>, the
/// <c>OpenSocket</c> seam), the key of the call from the real
/// <see cref="VoiceE2eeManager"/> with the fakes of its own tests.
/// </summary>
public sealed class VoiceServiceTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly Guid _channelId = Guid.NewGuid();
    private readonly MemoryVoiceRelay _relay = new();
    private readonly List<Call> _calls = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var call in _calls)
        {
            await call.Service.DisposeAsync();
            call.Devices.Dispose();
        }
    }

    [Fact]
    public async Task A_call_starts_reaches_the_relay_and_ends_with_a_goodbye()
    {
        var call = CreateCall();
        var changes = 0;
        call.Service.StateChanged += () => Interlocked.Increment(ref changes);
        var (ticket, session) = _relay.Join(call.Crypto.UserId, _channelId);

        await call.StartAsync(ticket);

        Assert.True(call.Service.IsActive);
        Assert.Equal(_channelId, call.Service.ActiveChannelId);
        Assert.Null(call.Service.LastError);
        Assert.True(changes > 0);
        Assert.True(call.Engine.Microphone.IsRunning);
        Assert.True(Assert.Single(call.Engine.Playbacks).IsRunning);
        // Connected: the relay validated the path and sends this session's audio here.
        await UntilAsync(() => session.Endpoint is not null);
        await UntilAsync(() => call.Service.IsE2eeReady);

        var before = Volatile.Read(ref changes);
        await call.Service.StopAsync();

        Assert.False(call.Service.IsActive);
        Assert.Null(call.Service.ActiveChannelId);
        Assert.Equal(0, call.Service.InputLevel);
        Assert.True(Volatile.Read(ref changes) > before);
        var socket = Assert.Single(_relay.Sockets);
        Assert.True(socket.SaidGoodbye(session));
        Assert.True(socket.IsDisposed);
        Assert.Null(_relay.Sessions.GetByNumber(session.Number));
        Assert.All(call.Engine.Captures, device => Assert.True(device.IsDisposed));
        Assert.All(call.Engine.Playbacks, device => Assert.True(device.IsDisposed));
    }

    [Fact]
    public async Task Muted_or_deafened_nothing_goes_out_and_deafening_mutes()
    {
        var call = CreateCall();
        var changes = 0;
        call.Service.StateChanged += () => Interlocked.Increment(ref changes);
        var (ticket, session) = _relay.Join(call.Crypto.UserId, _channelId);
        await call.StartReadyAsync(ticket);
        var socket = Assert.Single(_relay.Sockets);

        var before = Volatile.Read(ref changes);
        call.Service.SetMuted(true);
        Assert.True(call.Service.SelfMuted);
        Assert.False(call.Service.SelfDeafened);
        Assert.True(Volatile.Read(ref changes) > before);
        call.Engine.Speak(FakeAudioEngine.Loud, times: 5);

        call.Service.SetMuted(false);
        before = Volatile.Read(ref changes);
        call.Service.SetDeafened(true);
        Assert.True(call.Service.SelfMuted);
        Assert.True(call.Service.SelfDeafened);
        Assert.True(Volatile.Read(ref changes) > before);
        call.Engine.Speak(FakeAudioEngine.Loud, times: 5);

        // Hearing again does not open the microphone by itself.
        call.Service.SetDeafened(false);
        Assert.False(call.Service.SelfDeafened);
        Assert.True(call.Service.SelfMuted);
        call.Engine.Speak(FakeAudioEngine.Loud, times: 5);

        call.Service.SetMuted(false);
        call.Engine.Speak(FakeAudioEngine.Loud);

        // Datagrams go out in order: had a muted frame gone out, it would
        // be here before this one.
        await UntilAsync(() => socket.AudioPacketsOf(session) == 1);
        await Task.Delay(100);
        Assert.Equal(1, socket.AudioPacketsOf(session));
        Assert.True(call.Service.GetMetrics().PacketsSent >= 1);
    }

    [Fact]
    public async Task Push_to_talk_sends_only_while_held_and_voice_activation_only_when_loud()
    {
        var call = CreateCall();
        var (ticket, session) = _relay.Join(call.Crypto.UserId, _channelId);
        var settings = new AppSettings { VoiceMode = AppSettings.VoiceModePtt };
        await call.StartReadyAsync(ticket, settings);
        var socket = Assert.Single(_relay.Sockets);

        call.Engine.Speak(FakeAudioEngine.Loud, times: 3);
        call.Service.SetPushToTalk(true);
        call.Engine.Speak(FakeAudioEngine.Loud);
        await UntilAsync(() => socket.AudioPacketsOf(session) == 1);

        call.Service.SetPushToTalk(false);
        call.Engine.Speak(FakeAudioEngine.Loud, times: 3);
        // Silence still under push-to-talk: right after a loud frame the
        // microphone's filter rings for a moment, which voice activation
        // would rightly count as speech.
        call.Engine.Speak(FakeAudioEngine.Quiet, times: 2);

        settings.VoiceMode = AppSettings.VoiceModeVad;
        call.Service.ApplyLiveSettings(settings);
        call.Engine.Speak(FakeAudioEngine.Quiet, times: 3);
        call.Engine.Speak(FakeAudioEngine.Loud);

        await UntilAsync(() => socket.AudioPacketsOf(session) == 2);
        await Task.Delay(100);
        Assert.Equal(2, socket.AudioPacketsOf(session));
        Assert.True(call.Service.InputLevel > 0);
    }

    [Fact]
    public async Task Two_members_hear_each_other_through_the_relay()
    {
        var anna = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bert = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(_channelId, anna, bert);
        var annaCall = CreateCall(anna, hub);
        var bertCall = CreateCall(bert, hub);
        // Joined in the order the hub numbers them, as the server does.
        var (annaTicket, _) = _relay.Join(anna.UserId, _channelId);
        var (bertTicket, bertSession) = _relay.Join(bert.UserId, _channelId);
        await annaCall.StartReadyAsync(annaTicket);
        await bertCall.StartReadyAsync(bertTicket);
        await UntilAsync(() => bertSession.Endpoint is not null);
        Assert.Equal(annaCall.Service.SafetyNumber, bertCall.Service.SafetyNumber);

        // A few frames: the relay only hands audio on once both paths are
        // validated, which may take a frame or two.
        await UntilAsync(() =>
        {
            annaCall.Engine.Speak(FakeAudioEngine.Loud);
            return bertCall.Service.GetMetrics().PacketsReceived > 0;
        });

        Assert.Equal(0, annaCall.Service.GetMetrics().PacketsReceived);
        Assert.True(_relay.Stats.PacketsRelayed > 0);
    }

    [Fact]
    public async Task A_microphone_that_stops_during_a_call_is_opened_again_and_reported()
    {
        var call = CreateCall();
        var notices = new List<AudioDeviceNotice>();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        call.Service.AudioDeviceChanged += changed =>
        {
            lock (notices)
            {
                notices.AddRange(changed);
            }

            reported.TrySetResult();
        };
        var (ticket, _) = _relay.Join(call.Crypto.UserId, _channelId);
        await call.StartAsync(ticket);
        var pulled = call.Engine.Microphone;

        // Pulled out: its callbacks stop. The watchdog notices after its
        // stall period (three seconds).
        pulled.Unplugged = true;
        await reported.Task.WaitAsync(Patience);

        AudioDeviceNotice notice;
        lock (notices)
        {
            notice = Assert.Single(notices);
        }

        Assert.Equal(new AudioDeviceNotice(AudioDeviceKind.Capture, true, FakeAudioEngine.MicrophoneName), notice);
        Assert.True(pulled.IsDisposed);
        Assert.NotSame(pulled, call.Engine.Microphone);
        Assert.True(call.Service.IsActive);
        // The output kept calling back: it was left alone.
        Assert.Single(call.Engine.Playbacks);
    }

    [Fact]
    public async Task A_microphone_that_cannot_be_opened_is_reported_once_and_again_when_it_is_back()
    {
        var call = CreateCall();
        var notices = new List<AudioDeviceNotice>();
        call.Service.AudioDeviceChanged += changed => notices.AddRange(changed);
        var (ticket, _) = _relay.Join(call.Crypto.UserId, _channelId);
        await call.StartAsync(ticket);

        call.Engine.FailCapture = true;
        call.Service.ReopenAudio(AudioDeviceKind.Capture);
        call.Service.ReopenAudio(AudioDeviceKind.Capture);
        call.Engine.FailCapture = false;
        call.Service.ReopenAudio(AudioDeviceKind.Capture);

        Assert.Equal(
            [
                new AudioDeviceNotice(AudioDeviceKind.Capture, false, FakeAudioEngine.MicrophoneName),
                new AudioDeviceNotice(AudioDeviceKind.Capture, true, FakeAudioEngine.MicrophoneName)
            ],
            notices);
        Assert.True(call.Engine.Microphone.IsRunning);
        Assert.True(call.Service.IsActive);
    }

    [Fact]
    public async Task A_broken_connection_is_reported_once_and_a_rejoin_starts_afresh_and_keeps_the_mute()
    {
        var call = CreateCall();
        var losses = new List<string>();
        call.Service.ConnectionLost += reason =>
        {
            lock (losses)
            {
                losses.Add(reason);
            }
        };
        var (ticket, session) = _relay.Join(call.Crypto.UserId, _channelId);
        await call.StartReadyAsync(ticket);
        var socket = Assert.Single(_relay.Sockets);

        socket.FailSends = true;
        call.Engine.Speak(FakeAudioEngine.Loud, times: 3);
        await UntilAsync(() => Count(losses) == 1);
        await Task.Delay(200);
        Assert.Equal(["Die Voice-Sendeverbindung wurde unterbrochen."], Snapshot(losses));

        // As the shell does: stop, ask the server for a new ticket, start
        // again muted, as the user was.
        await call.Service.StopAsync();
        var (rejoin, newSession) = _relay.Join(call.Crypto.UserId, _channelId);
        await call.StartReadyAsync(rejoin, startMuted: true);

        Assert.NotEqual(session.Number, newSession.Number);
        Assert.True(call.Service.IsActive);
        Assert.True(call.Service.SelfMuted);
        await UntilAsync(() => newSession.Endpoint is not null);
        var newSocket = _relay.Sockets[^1];
        Assert.NotSame(socket, newSocket);
        call.Engine.Speak(FakeAudioEngine.Loud, times: 3);
        call.Service.SetMuted(false);
        call.Engine.Speak(FakeAudioEngine.Loud);
        await UntilAsync(() => newSocket.AudioPacketsOf(newSession) == 1);

        // A loss of the new session is reported again.
        newSocket.FailReceives();
        await UntilAsync(() => Count(losses) == 2);
        Assert.Equal("Die Voice-Empfangsverbindung wurde unterbrochen.", Snapshot(losses)[1]);
    }

    [Fact]
    public async Task A_relay_that_falls_silent_is_a_lost_connection_after_fifteen_seconds()
    {
        // Time passes on this clock only when the test says so.
        long now = 1_000_000;
        var call = CreateCall(heartbeatClock: () => Interlocked.Read(ref now), heartbeatInterval: TimeSpan.FromMilliseconds(20));
        var losses = new List<string>();
        call.Service.ConnectionLost += reason =>
        {
            lock (losses)
            {
                losses.Add(reason);
            }
        };
        var (ticket, _) = _relay.Join(call.Crypto.UserId, _channelId);
        await call.StartReadyAsync(ticket);
        var socket = Assert.Single(_relay.Sockets);

        // The network swallows everything from now on, without an error. A
        // pong already on its way still lands, a moment later.
        socket.DropSends = true;
        await Task.Delay(300);
        Interlocked.Add(ref now, VoiceService.SilenceLimitMilliseconds - 1_000);
        await Task.Delay(300);
        Assert.Equal(0, Count(losses));

        // Past the limit it is reported. Should that late pong have landed
        // only after the step above (a slow machine), the silence counts
        // from it: the clock moves on until the report, within one more limit.
        var advanced = 0L;
        while (Count(losses) == 0)
        {
            Assert.True(advanced <= VoiceService.SilenceLimitMilliseconds, "The silence was not reported.");
            Interlocked.Add(ref now, 2_000);
            advanced += 2_000;
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (Count(losses) == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
        }

        Assert.Equal(["Die Voice-Gegenstelle antwortet nicht mehr."], Snapshot(losses));

        // Reported once, however long the silence lasts.
        Interlocked.Add(ref now, 60_000);
        await Task.Delay(300);
        Assert.Equal(1, Count(losses));
    }

    [Fact]
    public async Task What_keeps_a_call_from_starting_is_reported_in_words_and_nothing_stays_open()
    {
        var call = CreateCall();
        var (ticket, _) = _relay.Join(call.Crypto.UserId, _channelId);

        var broken = await Assert.ThrowsAsync<VoiceServiceException>(() => call.StartAsync(ticket with { Key = "not a key" }));
        Assert.Equal("Der Voice-Schlüssel des Servers ist ungültig.", broken.Message);
        Assert.Equal(broken.Message, call.Service.LastError);

        call.Engine.HasDevices = false;
        var noDevices = await Assert.ThrowsAsync<VoiceServiceException>(() => call.StartAsync(ticket));
        Assert.Equal("Mikrofon oder Ausgabegerät konnte nicht geöffnet werden.", noDevices.Message);
        var noMicrophone = await Assert.ThrowsAsync<VoiceServiceException>(() =>
            call.Service.StartMicTestAsync(new AppSettings()));
        Assert.Equal("Kein Mikrofon gefunden.", noMicrophone.Message);

        call.Engine.HasDevices = true;
        call.Engine.FailRefresh = true;
        var noAudio = await Assert.ThrowsAsync<VoiceServiceException>(() => call.StartAsync(ticket));
        Assert.Equal("Mikrofon oder Ausgabegerät konnte nicht geöffnet werden.", noAudio.Message);

        call.Engine.FailRefresh = false;
        call.Engine.FailCapture = true;
        var failed = await Assert.ThrowsAsync<VoiceServiceException>(() => call.StartAsync(ticket));
        Assert.Equal("Die Voice-Verbindung konnte nicht gestartet werden.", failed.Message);
        Assert.Equal(failed.Message, call.Service.LastError);
        Assert.False(call.Service.IsActive);
        Assert.Null(call.Service.ActiveChannelId);
        // The output opened before the microphone failed is closed again.
        Assert.All(call.Engine.Playbacks, device => Assert.True(device.IsDisposed));

        // A start that works clears the last error.
        call.Engine.FailCapture = false;
        await call.StartAsync(ticket);
        Assert.Null(call.Service.LastError);
        Assert.True(call.Service.IsActive);
    }

    private Call CreateCall(
        FakeVoiceCrypto? crypto = null,
        FakeVoiceHub? hub = null,
        Func<long>? heartbeatClock = null,
        TimeSpan? heartbeatInterval = null)
    {
        crypto ??= new FakeVoiceCrypto(Guid.NewGuid());
        hub ??= new FakeVoiceHub(_channelId, crypto);
        var engine = new FakeAudioEngine();
        var devices = new AudioDeviceService(() => engine);
        var service = new VoiceService(devices, new VoiceE2eeManager(crypto, hub.GetTransport(crypto.UserId)))
        {
            OpenSocket = _relay.Open,
            HeartbeatClock = heartbeatClock ?? (() => Environment.TickCount64),
            HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(5)
        };
        var call = new Call(crypto, engine, devices, service);
        _calls.Add(call);
        return call;
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The call did not get there in time.");
            await Task.Delay(20);
        }
    }

    private static int Count(List<string> losses)
    {
        lock (losses)
        {
            return losses.Count;
        }
    }

    private static string[] Snapshot(List<string> losses)
    {
        lock (losses)
        {
            return [.. losses];
        }
    }

    private sealed record Call(FakeVoiceCrypto Crypto, FakeAudioEngine Engine, AudioDeviceService Devices, VoiceService Service)
    {
        public Task StartAsync(VoiceTicketDto ticket, AppSettings? settings = null, bool startMuted = false) =>
            Service.StartAsync(ticket, "127.0.0.1", settings ?? new AppSettings(), privateRoom: false, startMuted: startMuted);

        /// <summary>Started, and holding the key of the call: only then does audio go out.</summary>
        public async Task StartReadyAsync(VoiceTicketDto ticket, AppSettings? settings = null, bool startMuted = false)
        {
            await StartAsync(ticket, settings, startMuted);
            await UntilAsync(() => Service.IsE2eeReady);
        }
    }
}
