using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Concentus;
using Concentus.Enums;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Structs;
using Inferno.Shared.Contracts;
using Inferno.Shared.Voice;

namespace Inferno.Client.Services;

public sealed class VoiceService(
    AudioDeviceService audioDevices,
    VoiceE2eeManager voiceE2ee) : IAsyncDisposable
{
    private static readonly AudioFormat VoiceFormat = new()
    {
        Format = SampleFormat.F32,
        Channels = 1,
        Layout = ChannelLayout.Mono,
        SampleRate = VoiceProtocol.SampleRate
    };

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Lock _captureGate = new();
    private readonly Lock _metricsGate = new();
    private readonly VoiceLossCounter _lossCounter = new();
    // Monotonic milliseconds (Environment.TickCount64) for everything that
    // measures time spans: the wall clock can step (NTP, suspend, manual
    // change), which held the voice-activation gate open, forced reconnects
    // or skewed the jitter figure.
    private readonly Dictionary<Guid, long> _lastArrivals = [];
    private int _metricPacketsSent;
    private int _metricPacketsReceived;
    private double _metricJitterMs;
    private readonly float[] _captureFrame = new float[VoiceProtocol.FrameSamples];
    private readonly short[] _pcmShorts = new short[VoiceProtocol.FrameSamples];
    // As large as an end-to-end frame can carry: a larger Opus frame could
    // not be sent at all (at 32 kbit/s a frame has about 80 bytes).
    private readonly byte[] _opusBuffer = new byte[Inferno.Shared.Crypto.VoiceE2eeCrypto.MaxFrameOpusSize];
    private int _captureOffset;
    private float _highPassLastInput;
    private float _highPassLastOutput;
    private float _inputLevel;
    private long _vadHoldUntilMs;
    private bool _pttHeld;
    private long _sequence;
    private long _lastPongTicks;
    private bool _disposed;
    private int _connectionLostRaised;

    /// <summary>
    /// 1 once the relay sends this session's audio here: it has seen our
    /// answer to its path challenge, or it does not validate paths at all.
    /// </summary>
    private int _pathValidated;

    // One AES-GCM context per session for everything this client seals
    // (capture thread, keep-alive loop, receive loop). A new one per packet
    // cost a key schedule and a native handle 50 times a second.
    private readonly Lock _sealGate = new();

    // MAC keys of the session (see VoiceProtocol.DeriveKeys); null once it ended.
    private byte[]? _clientToRelayKey;
    private byte[]? _relayToClientKey;

    private VoiceTicketDto? _ticket;
    private uint _session;
    private byte[]? _key;
    private IVoiceDatagramSocket? _udp;
    private CancellationTokenSource? _cts;
    private Channel<byte[]>? _sendChannel;
    private Task? _sendTask;
    private Task? _receiveTask;
    private Task? _keepAliveTask;
    private Task? _heartbeatTask;

    private IOpusEncoder? _encoder;
    private VoiceMixerProvider? _mixer;
    private AudioPlaybackDevice? _playbackDevice;
    private SoundPlayer? _player;
    private SoundPlayer? _monitorPlayer;
    private MicMonitorProvider? _monitorProvider;
    private float[] _monitorScratch = [];
    private AudioCaptureDevice? _captureDevice;
    private AudioCaptureDevice? _testCaptureDevice;
    private readonly Lock _micTestGate = new();

    // Audio devices are opened, closed and reopened under this lock, on the
    // thread pool: device work blocks (a Bluetooth headset can take a second
    // to open), and from the UI thread it froze the window on join and leave.
    private readonly Lock _deviceGate = new();
    private readonly AudioWatchdog _audioWatchdog = new();
    private Task? _audioWatchdogTask;
    private bool _captureUnavailable;
    private bool _playbackUnavailable;
    private AppSettings _settings = new();
    private readonly VoiceE2eeManager _voiceE2ee = voiceE2ee;

    private void OnVoiceE2eeStateChanged() => StateChanged?.Invoke();

    /// <summary>
    /// Opens the call's socket to the relay. Replaceable in tests, which hand
    /// the datagrams to the relay engine in memory.
    /// </summary>
    internal Func<IPEndPoint, IVoiceDatagramSocket> OpenSocket { get; init; } = relay => new UdpVoiceSocket(relay);

    /// <summary>A relay that answers no ping for this long counts as a lost connection.</summary>
    internal const long SilenceLimitMilliseconds = 15_000;

    /// <summary>
    /// Monotonic milliseconds of the heartbeat (the last answer of the relay
    /// and the check against it). Replaceable in tests, which let time pass
    /// without waiting for it.
    /// </summary>
    internal Func<long> HeartbeatClock { get; init; } = () => Environment.TickCount64;

    /// <summary>How often the heartbeat looks at the last answer. Shorter in tests.</summary>
    internal TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(5);

    public bool IsActive { get; private set; }
    public Guid? ActiveChannelId { get; private set; }
    public bool SelfMuted { get; private set; }
    public bool SelfDeafened { get; private set; }
    public float InputLevel => Volatile.Read(ref _inputLevel);
    public string? LastError { get; private set; }
    public string E2eeStatusText => _voiceE2ee.StatusText;
    public string? SafetyNumber => _voiceE2ee.SafetyNumber;
    /// <summary>One image of this device's screen share, sealed with the key of the call; null without one.</summary>
    public byte[]? SealScreenFrame(byte[] image) => _voiceE2ee.SealScreenFrame(image);

    /// <summary>Opens an image of a member's screen share with the key of the call.</summary>
    public ScreenFrameOpen TryOpenScreenFrame(Guid senderUserId, byte[] frame, out byte[]? image) =>
        _voiceE2ee.TryOpenScreenFrame(senderUserId, frame, out image);

    /// <summary>This device holds the key of the call: it hears the others and they hear it.</summary>
    public bool IsE2eeReady => _voiceE2ee.IsReady;

    /// <summary>The call cannot be encrypted for this device; <see cref="E2eeStatusText"/> says why.</summary>
    public bool E2eeHasProblem => _voiceE2ee.HasProblem;

    /// <summary>See <see cref="VoiceE2eeManager.SetVisibleMembers"/>.</summary>
    public void SetVisibleVoiceMembers(Guid channelId, IEnumerable<Guid> userIds) =>
        _voiceE2ee.SetVisibleMembers(channelId, userIds);

    /// <summary>See <see cref="VoiceE2eeManager.IsNotAdmitted"/>.</summary>
    public bool IsNotAdmitted(Guid channelId, Guid userId) => _voiceE2ee.IsNotAdmitted(channelId, userId);

    public event Action? StateChanged;
    public event Action<string>? ConnectionLost;

    /// <summary>
    /// Audio devices stopped during a call and were opened again, or are not
    /// available for now (raised once per change, from a worker thread; both
    /// devices together when both stopped).
    /// </summary>
    public event Action<IReadOnlyList<AudioDeviceNotice>>? AudioDeviceChanged;

    /// <param name="privateRoom">
    /// The voice room of a private room: only its members by the owner's
    /// signed list get the key of the call (see <see cref="VoiceE2eeManager.StartAsync"/>).
    /// </param>
    /// <param name="startMuted">
    /// Muted from the first captured frame (a reconnect keeps the user's
    /// mute). Applied after the start, a frame or two of open microphone went
    /// out for a user who had muted.
    /// </param>
    public async Task StartAsync(
        VoiceTicketDto ticket,
        string fallbackHost,
        AppSettings settings,
        bool privateRoom,
        CancellationToken cancellationToken = default,
        bool startMuted = false,
        bool startDeafened = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            await StopMicTestAsync();
            await StopCoreAsync();
            LastError = null;

            if (ticket.Session == 0 || !VoiceProtocol.TryDecodeKey(ticket.Key, out var key))
            {
                throw new VoiceServiceException("Der Voice-Schlüssel des Servers ist ungültig.");
            }

            if (!await Task.Run(() => audioDevices.TryRefreshDevices(out _), cancellationToken) ||
                audioDevices.InputDevices.Count == 0 ||
                audioDevices.OutputDevices.Count == 0)
            {
                throw new VoiceServiceException("Mikrofon oder Ausgabegerät konnte nicht geöffnet werden.");
            }

            var host = string.IsNullOrWhiteSpace(ticket.UdpHost) ? fallbackHost : ticket.UdpHost;
            var address = await ResolveHostAsync(host, cancellationToken)
                          ?? throw new VoiceServiceException("Der Voice-Server ist nicht erreichbar.");
            var endpoint = new IPEndPoint(address, ticket.UdpPort);

            ResetMetrics();
            Interlocked.Exchange(ref _connectionLostRaised, 0);
            Interlocked.Exchange(ref _lastPongTicks, HeartbeatClock());
            _settings = settings.Clone();
            _voiceE2ee.StateChanged -= OnVoiceE2eeStateChanged;
            _voiceE2ee.StateChanged += OnVoiceE2eeStateChanged;
            await _voiceE2ee.StartAsync(ticket.ChannelId, privateRoom, cancellationToken);
            _ticket = ticket;
            _session = ticket.Session;
            _key = key;
            var (clientToRelay, relayToClient) = VoiceProtocol.DeriveKeys(key);
            lock (_sealGate)
            {
                _clientToRelayKey = clientToRelay;
                _relayToClientKey = relayToClient;
            }

            Volatile.Write(ref _pathValidated, 0);
            // Start at the current time in milliseconds instead of 0. Frames
            // are sent at most 50 per second, so the counter stays ahead of
            // any earlier session: receivers keep one replay window per E2EE
            // epoch and sender across rejoins, and their jitter buffer sees a
            // forward jump rather than sequences going backwards.
            _sequence = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _pttHeld = false;
            SelfMuted = startMuted || startDeafened;
            SelfDeafened = startDeafened;

            _encoder = OpusCodecFactory.CreateEncoder(
                VoiceProtocol.SampleRate,
                1,
                OpusApplication.OPUS_APPLICATION_VOIP);
            _encoder.Bitrate = Math.Clamp(ticket.Bitrate, 16_000, 64_000);
            _encoder.UseVBR = true;
            _encoder.UseInbandFEC = true;
            // Opus only adds forward error correction for an expected loss
            // above zero; the receivers recover a lost frame from it.
            _encoder.PacketLossPercent = 10;
            _encoder.UseDTX = false;
            _encoder.Complexity = 5;

            _mixer = new VoiceMixerProvider();
            _player = new SoundPlayer(audioDevices.Engine, VoiceFormat, _mixer)
            {
                Name = "Inferno Voice",
                Volume = (float)Math.Clamp(_settings.OutputVolume, 0, 1),
                Mute = SelfDeafened
            };
            _monitorProvider = new MicMonitorProvider();
            _monitorPlayer = new SoundPlayer(audioDevices.Engine, VoiceFormat, _monitorProvider)
            {
                Name = "Inferno Mic Monitor",
                Volume = (float)Math.Clamp(_settings.OutputVolume * 0.7, 0, 1),
                Mute = !_settings.MonitorInput || SelfDeafened
            };

            await Task.Run(
                () =>
                {
                    lock (_deviceGate)
                    {
                        OpenPlayback();
                        OpenCapture();
                    }
                },
                cancellationToken);
            _audioWatchdog.Reset(Environment.TickCount64);
            _captureUnavailable = false;
            _playbackUnavailable = false;

            _udp = OpenSocket(endpoint);

            _cts = new CancellationTokenSource();
            _sendChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(24)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

            // On the thread pool: started from the UI thread, the loops'
            // continuations ran on the UI dispatcher, so every datagram was
            // decrypted and mixed there and a busy UI (a long history being
            // rendered) delayed and dropped voice.
            var loopToken = _cts.Token;
            _sendTask = Task.Run(() => SendLoopAsync(loopToken), CancellationToken.None);
            _receiveTask = Task.Run(() => ReceiveLoopAsync(loopToken), CancellationToken.None);
            _keepAliveTask = Task.Run(() => KeepAliveLoopAsync(loopToken), CancellationToken.None);
            _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(loopToken), CancellationToken.None);
            _audioWatchdogTask = Task.Run(() => AudioWatchdogLoopAsync(loopToken), CancellationToken.None);

            EnqueueHello();
            EnqueueHello();
            EnqueueHello();

            ActiveChannelId = ticket.ChannelId;
            IsActive = true;
            StateChanged?.Invoke();
        }
        catch (Exception exception)
        {
            ClientLog.Error(exception, "Voice start failed.");
            LastError = exception is VoiceServiceException
                ? exception.Message
                : "Die Voice-Verbindung konnte nicht gestartet werden.";
            await StopCoreAsync();
            throw new VoiceServiceException(LastError!);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StartMicTestAsync(AppSettings settings)
    {
        if (IsActive)
        {
            return;
        }

        AudioCaptureDevice? previous;
        lock (_micTestGate)
        {
            previous = DetachMicTest();
        }

        if (previous is not null)
        {
            await Task.Run(() => CloseMicTest(previous));
        }

        if (!await Task.Run(() => audioDevices.TryRefreshDevices(out _)) ||
            audioDevices.InputDevices.Count == 0)
        {
            throw new VoiceServiceException("Kein Mikrofon gefunden.");
        }

        try
        {
            var device = await Task.Run(() =>
            {
                var opened = audioDevices.Engine.InitializeCaptureDevice(
                    audioDevices.ResolveInput(settings.InputDevice),
                    VoiceFormat);
                opened.OnAudioProcessed += OnMicTestAudioProcessed;
                opened.Start();
                return opened;
            });

            lock (_micTestGate)
            {
                _testCaptureDevice = device;
                _settings.InputGain = settings.InputGain;
                _settings.VadThreshold = settings.VadThreshold;
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Microphone self-test could not be opened.");
            throw new VoiceServiceException("Das Mikrofon konnte für den Test nicht geöffnet werden.");
        }
    }

    public void SetMicTestGain(double gain)
    {
        if (!IsActive)
        {
            _settings.InputGain = gain;
        }
    }

    public async Task StopMicTestAsync()
    {
        AudioCaptureDevice? device;
        lock (_micTestGate)
        {
            device = DetachMicTest();
        }

        if (device is not null)
        {
            await Task.Run(() => CloseMicTest(device));
        }

        if (!IsActive)
        {
            Volatile.Write(ref _inputLevel, 0);
        }
    }

    private AudioCaptureDevice? DetachMicTest()
    {
        var device = _testCaptureDevice;
        _testCaptureDevice = null;
        device?.OnAudioProcessed -= OnMicTestAudioProcessed;
        return device;
    }

    private static void CloseMicTest(AudioCaptureDevice device)
    {
        try
        {
            device.Stop();
            device.Dispose();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not stop the microphone self-test.");
        }
    }

    private void OnMicTestAudioProcessed(Span<float> samples, Capability capability)
    {
        if (capability != Capability.Record || IsActive)
        {
            return;
        }

        var gain = (float)Math.Clamp(_settings.InputGain, 0.25, 3.0);
        float sum = 0;
        foreach (var sample in samples)
        {
            var value = sample * gain;
            sum += value * value;
        }

        if (samples.Length == 0)
        {
            return;
        }

        var rms = MathF.Sqrt(sum / samples.Length);
        var level = Math.Clamp(rms * 4.5f, 0, 1);
        Volatile.Write(ref _inputLevel, level);
    }

    public void SetMuted(bool muted)
    {
        SelfMuted = muted;
        StateChanged?.Invoke();
    }

    public void SetDeafened(bool deafened)
    {
        SelfDeafened = deafened;
        if (deafened)
        {
            SelfMuted = true;
        }

        if (_player is not null)
        {
            _player.Mute = deafened;
        }

        if (_monitorPlayer is not null)
        {
            _monitorPlayer.Mute = deafened || !_settings.MonitorInput;
        }

        if (deafened)
        {
            _monitorProvider?.Clear();
        }

        StateChanged?.Invoke();
    }

    public void SetPushToTalk(bool held) => _pttHeld = held;

    public void ApplyOutputVolume(double volume)
    {
        _settings.OutputVolume = volume;
        if (_player is not null && !SelfDeafened)
        {
            _player.Volume = (float)Math.Clamp(volume, 0, 1);
        }
    }

    public void ApplyLiveSettings(AppSettings settings)
    {
        _settings.InputGain = settings.InputGain;
        _settings.VadThreshold = settings.VadThreshold;
        _settings.VoiceMode = settings.VoiceMode;
        _settings.PushToTalkKey = settings.PushToTalkKey;
        _settings.OutputVolume = settings.OutputVolume;
        _settings.MonitorInput = settings.MonitorInput;
        ApplyOutputVolume(settings.OutputVolume);
        if (_monitorPlayer is not null)
        {
            _monitorPlayer.Mute = SelfDeafened || !settings.MonitorInput;
        }

        if (_monitorProvider is not null && !settings.MonitorInput)
        {
            _monitorProvider.Clear();
        }
    }

    public IReadOnlyDictionary<Guid, float> GetRemoteLevels() =>
        _mixer?.GetLevels() ?? new Dictionary<Guid, float>();

    public void RemoveSender(Guid userId) => _mixer?.RemoveSender(userId);

    public void SetUserVolume(Guid userId, double volume) =>
        _mixer?.SetVolume(userId, (float)volume);

    public VoiceMetrics GetMetrics()
    {
        lock (_metricsGate)
        {
            return new VoiceMetrics(
                _metricPacketsSent,
                _metricPacketsReceived,
                _lossCounter.Lost,
                _metricJitterMs);
        }
    }

    private void ResetMetrics()
    {
        lock (_metricsGate)
        {
            _lossCounter.Clear();
            _lastArrivals.Clear();
            _metricPacketsSent = 0;
            _metricPacketsReceived = 0;
            _metricJitterMs = 0;
        }
    }

    private void RegisterReceivedPacket(Guid senderId, long senderSequence, int controlCount)
    {
        var now = Environment.TickCount64;
        lock (_metricsGate)
        {
            _metricPacketsReceived++;
            _lossCounter.Register(senderId, senderSequence, controlCount);

            if (_lastArrivals.TryGetValue(senderId, out var lastArrival))
            {
                var interval = (double)(now - lastArrival);
                var deviation = Math.Abs(interval - VoiceProtocol.FrameSizeMs);
                _metricJitterMs += (deviation - _metricJitterMs) / 16.0;
            }

            _lastArrivals[senderId] = now;
        }
    }

    private void OnAudioProcessed(Span<float> samples, Capability capability)
    {
        _audioWatchdog.CaptureAlive(Environment.TickCount64);
        if (!IsActive || capability != Capability.Record)
        {
            return;
        }

        lock (_captureGate)
        {
            var gain = (float)Math.Clamp(_settings.InputGain, 0.25, 3.0);
            var threshold = (float)Math.Clamp(_settings.VadThreshold, 0.002, 0.2);

            if (_monitorProvider is not null && _settings.MonitorInput && !SelfDeafened)
            {
                if (_monitorScratch.Length < samples.Length)
                {
                    _monitorScratch = new float[samples.Length];
                }

                for (var index = 0; index < samples.Length; index++)
                {
                    _monitorScratch[index] = samples[index] * gain;
                }

                _monitorProvider.Write(_monitorScratch.AsSpan(0, samples.Length));
            }

            foreach (var raw in samples)
            {
                var input = raw * gain;
                var output = HighPass(input);
                _captureFrame[_captureOffset++] = output;

                if (_captureOffset < _captureFrame.Length)
                {
                    continue;
                }

                float sum = 0;
                for (var index = 0; index < _captureFrame.Length; index++)
                {
                    var sample = _captureFrame[index];
                    sum += sample * sample;
                }

                var rms = MathF.Sqrt(sum / _captureFrame.Length);
                var displayLevel = Math.Clamp(rms * 4.5f, 0, 1);
                Volatile.Write(ref _inputLevel, displayLevel);

                var now = Environment.TickCount64;
                var voiceActive = _settings.VoiceMode == AppSettings.VoiceModePtt
                    ? _pttHeld
                    : rms >= threshold;

                if (_settings.VoiceMode != AppSettings.VoiceModePtt && rms >= threshold)
                {
                    _vadHoldUntilMs = now + 260;
                }

                if (_settings.VoiceMode != AppSettings.VoiceModePtt && now < _vadHoldUntilMs)
                {
                    voiceActive = true;
                }

                // Without the key of the call nothing goes out: there is no
                // unencrypted audio.
                if (voiceActive && !SelfMuted && !SelfDeafened && _voiceE2ee.IsReady)
                {
                    SendFrame();
                }

                _captureOffset = 0;
            }
        }
    }

    private float HighPass(float input)
    {
        const float cutoffHz = 85f;
        var rc = 1f / (2f * MathF.PI * cutoffHz);
        var dt = 1f / VoiceProtocol.SampleRate;
        var alpha = rc / (rc + dt);
        var output = alpha * (_highPassLastOutput + input - _highPassLastInput);
        _highPassLastInput = input;
        _highPassLastOutput = output;
        return output;
    }

    private void SendFrame()
    {
        if (_encoder is null || _key is null || _sendChannel is null)
        {
            return;
        }

        for (var index = 0; index < _captureFrame.Length; index++)
        {
            _pcmShorts[index] = (short)(Math.Clamp(_captureFrame[index], -1f, 1f) * short.MaxValue);
        }

        int encoded;
        try
        {
            encoded = _encoder.Encode(
                _pcmShorts.AsSpan(),
                _pcmShorts.Length,
                _opusBuffer.AsSpan(),
                _opusBuffer.Length);
        }
        catch (Exception exception)
        {
            ClientLog.WarningThrottled("opus-encode", exception, "Opus encode failed; dropping the frame.");
            return;
        }

        if (encoded <= 0)
        {
            return;
        }

        var sequence = Interlocked.Increment(ref _sequence) - 1;
        var payload = _voiceE2ee.EncryptFrame(_opusBuffer.AsSpan(0, encoded), sequence);
        if (payload is null)
        {
            return;
        }

        byte[]? datagram;
        try
        {
            datagram = Seal(VoicePacketType.Audio, sequence, payload);
        }
        catch (Exception exception)
        {
            ClientLog.WarningThrottled("voice-seal", exception, "Voice packet seal failed; dropping the frame.");
            return;
        }

        // Null once the session stopped: a capture callback that was already
        // running when the stop began must not throw on the audio thread.
        if (datagram is not null && _sendChannel?.Writer.TryWrite(datagram) == true)
        {
            lock (_metricsGate)
            {
                _metricPacketsSent++;
            }
        }
    }

    /// <summary>Seals a packet for the relay; null once the session has ended.</summary>
    private byte[]? Seal(VoicePacketType type, long sequence, ReadOnlySpan<byte> payload)
    {
        lock (_sealGate)
        {
            return _clientToRelayKey is { } key
                ? VoiceProtocol.SealClientPacket(type, _session, sequence, payload, key)
                : null;
        }
    }

    private void EnqueueHello() => EnqueueControl(VoicePacketType.Hello, challengeResponse: null);

    /// <summary>
    /// Queues a Hello or Keep-Alive. Both tell the relay that this client
    /// answers path challenges; <paramref name="challengeResponse"/> echoes
    /// the challenge of the relay's last Pong, which is what makes the relay
    /// send audio to this address.
    /// </summary>
    private void EnqueueControl(VoicePacketType type, ulong? challengeResponse)
    {
        var channel = _sendChannel;
        if (channel is null)
        {
            return;
        }

        Span<byte> control = stackalloc byte[VoiceProtocol.MaxControlPayloadSize];
        var length = VoiceProtocol.WriteClientControl(control, challengeResponse);
        var sequence = Interlocked.Increment(ref _sequence) - 1;
        if (Seal(type, sequence, control[..length]) is { } datagram)
        {
            channel.Writer.TryWrite(datagram);
        }
    }

    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        var channel = _sendChannel;
        var udp = _udp;
        if (channel is null || udp is null)
        {
            return;
        }

        try
        {
            await foreach (var datagram in channel.Reader.ReadAllAsync(cancellationToken))
            {
                await udp.SendAsync(datagram, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ClientLog.Error(exception, "Voice send loop stopped.");
            RaiseConnectionLost("Die Voice-Sendeverbindung wurde unterbrochen.");
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var udp = _udp;
        byte[]? key;
        lock (_sealGate)
        {
            key = _relayToClientKey is { } current ? (byte[])current.Clone() : null;
        }

        var mixer = _mixer;
        if (udp is null || key is null || mixer is null)
        {
            return;
        }

        // One buffer for the whole session instead of a new array and
        // endpoint for every datagram. The socket is connected, so it only
        // delivers datagrams from the relay. One byte more than the largest
        // valid datagram keeps an oversized one from being cut to a valid
        // length.
        var datagram = new byte[VoiceProtocol.MaxDatagramSize + 1];
        // The relay numbers its Pongs to this client with one counter; the
        // window rejects a replayed one (a stale "path validated"). Audio
        // has its own windows per epoch and speaker, after decryption.
        var pongReplay = new VoiceReplayWindow();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await udp.ReceiveAsync(datagram.AsMemory(), cancellationToken);
                // Our own uplink reflected back does not pass: it carries a
                // MAC under the other direction's key.
                if (!VoiceProtocol.TryOpenRelayPacket(datagram.AsSpan(0, received), key, out var header, out var payload))
                {
                    continue;
                }

                if (header.Type == VoicePacketType.Pong)
                {
                    if (pongReplay.TryAccept(header.Sequence))
                    {
                        Interlocked.Exchange(ref _lastPongTicks, HeartbeatClock());
                        HandlePong(payload);
                    }

                    continue;
                }

                // Audio: the speaker's number in the room, from the list of
                // participants the encryption keeps.
                if (!_voiceE2ee.TryGetSpeaker(header.Speaker, out var senderId))
                {
                    continue;
                }

                RegisterReceivedPacket(senderId, header.Sequence, header.ControlCount);
                // Only what opens with the key of the call is played.
                if (_voiceE2ee.TryDecryptFrame(senderId, header.Sequence, payload, out var decrypted))
                {
                    mixer.AddPacket(senderId, header.Sequence, decrypted, header.ControlCount);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception exception) when (exception is not ObjectDisposedException)
        {
            ClientLog.Error(exception, "Voice receive loop stopped.");
            RaiseConnectionLost("Die Voice-Empfangsverbindung wurde unterbrochen.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// The relay only sends audio to an address that has echoed its
    /// challenge (so that nobody can point a room's audio at a third party
    /// with forged source addresses). Answer at once; the relay repeats the
    /// challenge with every Pong until it has seen the answer.
    /// </summary>
    private void HandlePong(ReadOnlySpan<byte> payload)
    {
        VoiceProtocol.ReadPongControl(payload, out var pathValidated, out var challenge);
        if (challenge is { } value)
        {
            Volatile.Write(ref _pathValidated, 0);
            EnqueueControl(VoicePacketType.KeepAlive, value);
            return;
        }

        Volatile.Write(ref _pathValidated, pathValidated ? 1 : 0);
    }

    private async Task KeepAliveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Every four seconds once the relay knows this address; every
            // second until then, so a lost Hello, challenge or answer costs a
            // second of silence at the start (or after a network change)
            // instead of four.
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var ticks = 0;
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                ticks++;
                if (Volatile.Read(ref _pathValidated) != 0 && ticks % KeepAliveSeconds != 0)
                {
                    continue;
                }

                EnqueueControl(VoicePacketType.KeepAlive, challengeResponse: null);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private const int KeepAliveSeconds = 4;

    private void RaiseConnectionLost(string reason)
    {
        if (!IsActive || Interlocked.Exchange(ref _connectionLostRaised, 1) != 0)
        {
            return;
        }

        ConnectionLost?.Invoke(reason);
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var lastPong = Interlocked.Read(ref _lastPongTicks);
                if (lastPong == 0)
                {
                    continue;
                }

                var age = HeartbeatClock() - lastPong;
                if (age > SilenceLimitMilliseconds)
                {
                    RaiseConnectionLost("Die Voice-Gegenstelle antwortet nicht mehr.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Opens the output device and plays the voice mix (and the mic monitor) on it.</summary>
    private void OpenPlayback()
    {
        var device = audioDevices.Engine.InitializePlaybackDevice(
            audioDevices.ResolveOutput(_settings.OutputDevice),
            VoiceFormat);
        try
        {
            device.OnAudioProcessed += OnPlaybackProcessed;
            if (_player is not null)
            {
                device.MasterMixer.AddComponent(_player);
            }

            if (_monitorPlayer is not null)
            {
                device.MasterMixer.AddComponent(_monitorPlayer);
            }

            device.Start();
        }
        catch
        {
            DisposePlayback(device);
            throw;
        }

        _playbackDevice = device;
        _player?.Play();
        _monitorPlayer?.Play();
    }

    private void OpenCapture()
    {
        var device = audioDevices.Engine.InitializeCaptureDevice(
            audioDevices.ResolveInput(_settings.InputDevice),
            VoiceFormat);
        try
        {
            device.OnAudioProcessed += OnAudioProcessed;
            device.Start();
        }
        catch
        {
            device.OnAudioProcessed -= OnAudioProcessed;
            device.Dispose();
            throw;
        }

        _captureDevice = device;
    }

    /// <summary>Stops the output device; the players stay for the next one.</summary>
    private void ClosePlayback()
    {
        if (_playbackDevice is { } device)
        {
            _playbackDevice = null;
            DisposePlayback(device);
        }
    }

    private void DisposePlayback(AudioPlaybackDevice device)
    {
        try
        {
            device.OnAudioProcessed -= OnPlaybackProcessed;
            if (_player is not null)
            {
                device.MasterMixer.RemoveComponent(_player);
            }

            if (_monitorPlayer is not null)
            {
                device.MasterMixer.RemoveComponent(_monitorPlayer);
            }

            device.Stop();
            device.Dispose();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not stop the playback device.");
        }
    }

    private void CloseCapture()
    {
        if (_captureDevice is not { } device)
        {
            return;
        }

        _captureDevice = null;
        try
        {
            device.OnAudioProcessed -= OnAudioProcessed;
            device.Stop();
            device.Dispose();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not stop the capture device.");
        }
    }

    private void OnPlaybackProcessed(Span<float> samples, Capability capability) =>
        _audioWatchdog.PlaybackAlive(Environment.TickCount64);

    /// <summary>
    /// Opens a device again that stopped calling back (see
    /// <see cref="AudioWatchdog"/>). The call stays connected meanwhile; a
    /// device that is gone for good is tried again with a growing pause.
    /// </summary>
    private async Task AudioWatchdogLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var due = _audioWatchdog.Due(Environment.TickCount64);
                if (due == AudioDeviceKind.None)
                {
                    continue;
                }

                // Start and stop own the devices; while one runs, look again
                // on the next tick rather than wait for it.
                if (!await _lifecycle.WaitAsync(0, cancellationToken))
                {
                    continue;
                }

                try
                {
                    if (cancellationToken.IsCancellationRequested || !IsActive)
                    {
                        return;
                    }

                    ReopenAudio(due);
                }
                finally
                {
                    _lifecycle.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Opens the devices in <paramref name="due"/> again and reports how that
    /// went (internal for the tests, which call it instead of waiting out
    /// the watchdog's stall and back-off).
    /// </summary>
    internal void ReopenAudio(AudioDeviceKind due)
    {
        // A headset that was pulled out is gone from the list, a new one
        // appears: look before choosing the device again.
        audioDevices.TryRefreshDevices(out _);
        var notices = new List<AudioDeviceNotice>(2);
        lock (_deviceGate)
        {
            if (due.HasFlag(AudioDeviceKind.Capture))
            {
                ClientLog.Warning("The microphone stopped delivering audio; opening it again.");
                CloseCapture();
                lock (_captureGate)
                {
                    _captureOffset = 0;
                }

                var opened = TryOpen(OpenCapture, "microphone");
                _audioWatchdog.Attempted(AudioDeviceKind.Capture, Environment.TickCount64);
                if (opened || !_captureUnavailable)
                {
                    notices.Add(new AudioDeviceNotice(
                        AudioDeviceKind.Capture,
                        opened,
                        _captureDevice?.Info?.Name ?? DefaultName(audioDevices.InputDevices)));
                }

                _captureUnavailable = !opened;
            }

            if (due.HasFlag(AudioDeviceKind.Playback))
            {
                ClientLog.Warning("The output device stopped playing; opening it again.");
                ClosePlayback();
                var opened = TryOpen(OpenPlayback, "output device");
                _audioWatchdog.Attempted(AudioDeviceKind.Playback, Environment.TickCount64);
                if (opened || !_playbackUnavailable)
                {
                    notices.Add(new AudioDeviceNotice(
                        AudioDeviceKind.Playback,
                        opened,
                        _playbackDevice?.Info?.Name ?? DefaultName(audioDevices.OutputDevices)));
                }

                _playbackUnavailable = !opened;
            }
        }

        if (notices.Count > 0)
        {
            AudioDeviceChanged?.Invoke(notices);
        }
    }

    /// <summary>The system default, opened as "no device": named as the list shows it.</summary>
    private static string? DefaultName(IReadOnlyList<AudioDeviceOption> devices) =>
        devices.FirstOrDefault(device => device.IsDefault)?.Name;

    private static bool TryOpen(Action open, string what)
    {
        try
        {
            open();
            return true;
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not open the {Device} again.", what);
            return false;
        }
    }

    private void CloseAudio()
    {
        lock (_deviceGate)
        {
            CloseCapture();
            if (_player is not null)
            {
                try
                {
                    _player.Stop();
                    _playbackDevice?.MasterMixer.RemoveComponent(_player);
                    _player.Dispose();
                }
                catch (Exception exception)
                {
                    ClientLog.Warning(exception, "Could not stop the voice player.");
                }

                _player = null;
            }

            ClosePlayback();
        }
    }

    private async Task StopCoreAsync()
    {
        await _voiceE2ee.StopAsync();
        var wasActive = IsActive;
        IsActive = false;
        ActiveChannelId = null;

        if (_sendChannel is not null)
        {
            _sendChannel.Writer.TryComplete();
            _sendChannel = null;
        }

        if (_cts is not null)
        {
            try
            {
                _cts.Cancel();
            }
            catch (Exception)
            {
            }
        }

        if (wasActive && _udp is not null)
        {
            try
            {
                var sequence = Interlocked.Increment(ref _sequence);
                if (Seal(VoicePacketType.Goodbye, sequence, []) is { } goodbye)
                {
                    await _udp.SendAsync(goodbye, CancellationToken.None);
                }
            }
            catch (Exception)
            {
            }
        }

        lock (_sealGate)
        {
            if (_clientToRelayKey is not null)
            {
                CryptographicOperations.ZeroMemory(_clientToRelayKey);
            }

            if (_relayToClientKey is not null)
            {
                CryptographicOperations.ZeroMemory(_relayToClientKey);
            }

            _clientToRelayKey = null;
            _relayToClientKey = null;
        }

        // The goodbye above goes out first: on quit the shell stops voice
        // without waiting, and the room should see the user leave at once.
        // Closing the devices blocks, so it runs on the thread pool and does
        // not come back to the caller's context (which may no longer be
        // pumped while the app shuts down). Without devices (voice was never
        // started) nothing yields, as before.
        if (_captureDevice is not null || _playbackDevice is not null || _player is not null)
        {
            await Task.Run(CloseAudio).ConfigureAwait(false);
        }

        var tasks = new[] { _sendTask, _receiveTask, _keepAliveTask, _heartbeatTask, _audioWatchdogTask }
            .Where(task => task is not null)
            .Cast<Task>()
            .ToArray();

        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAny(
                    Task.WhenAll(tasks),
                    Task.Delay(TimeSpan.FromSeconds(2)));
            }
            catch (Exception)
            {
            }
        }

        _sendTask = null;
        _receiveTask = null;
        _keepAliveTask = null;
        _heartbeatTask = null;
        _audioWatchdogTask = null;

        _udp?.Dispose();
        _udp = null;

        _monitorPlayer?.Stop();
        _monitorPlayer?.Dispose();
        _monitorPlayer = null;
        _monitorProvider?.Dispose();
        _monitorProvider = null;
        _mixer?.Dispose();
        _mixer = null;

        if (_encoder is IDisposable disposableEncoder)
        {
            disposableEncoder.Dispose();
        }

        _encoder = null;

        _cts?.Dispose();
        _cts = null;
        if (_key is not null)
        {
            CryptographicOperations.ZeroMemory(_key);
        }

        _key = null;
        _ticket = null;

        if (wasActive)
        {
            Volatile.Write(ref _inputLevel, 0);
            StateChanged?.Invoke();
        }
    }

    private static async Task<IPAddress?> ResolveHostAsync(string host, CancellationToken cancellationToken)
    {
        host = host.Trim().Trim('[', ']');
        if (IPAddress.TryParse(host, out var parsed))
        {
            return parsed;
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
            return addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)
                   ?? addresses.FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopMicTestAsync();
        await StopAsync();
        _lifecycle.Dispose();
    }
}
