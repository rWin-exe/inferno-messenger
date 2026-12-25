namespace Inferno.Client.Services;

public sealed class AppSettings
{
    public string ServerUrl { get; set; } = string.Empty;
    public string LastUsername { get; set; } = string.Empty;
    public bool RememberMe { get; set; } = true;
    public bool DesktopNotificationsEnabled { get; set; } = true;
    public bool MessageSoundsEnabled { get; set; } = true;
    public bool DoNotDisturb { get; set; }
    /// <summary>Seconds a notification stays on screen, 0 (off) to 10.</summary>
    public int NotificationDisplaySeconds { get; set => field = Math.Clamp(value, 0, 10); } = 10;
    public string DownloadDirectory { get; set; } = string.Empty;
    public string DownloadDirectoryName { get; set; } = string.Empty;
    public Dictionary<string, string> TrustedFingerprints { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string InputDevice { get; set; } = string.Empty;
    public string OutputDevice { get; set; } = string.Empty;
    public string VoiceMode { get; set; } = VoiceModeVad;
    public string PushToTalkKey { get; set; } = "LeftAlt";
    // Audio levels are clamped once, where they are set (C# 14 field-backed
    // properties): a hand-edited or corrupted settings file with NaN or an
    // absurd value can neither overdrive nor silence the audio path.

    /// <summary>Microphone gain, 0.25 to 3.</summary>
    public double InputGain { get; set => field = Finite(value, 1.0, 0.25, 3.0); } = 1.0;

    /// <summary>Voice activity threshold (RMS), 0.002 to 0.2.</summary>
    public double VadThreshold { get; set => field = Finite(value, 0.018, 0.002, 0.2); } = 0.018;

    /// <summary>Playback volume, 0 to 1.</summary>
    public double OutputVolume { get; set => field = Finite(value, 1.0, 0.0, 1.0); } = 1.0;
    public bool MonitorInput { get; set; }

    public string Theme { get; set; } = "dark";
    public string Accent { get; set; } = "amber";
    public string FontScale { get; set; } = "normal";
    public string Language { get; set; } = "de";
    public bool ReduceMotion { get; set; }

    /// <summary>The user has read that this system has no keychain for the keys.</summary>
    public bool NoKeychainNoticeDismissed { get; set; }
    public Dictionary<string, double> UserVolumes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> MutedRoomIds { get; set; } = [];
    public List<string> MutedWhisperIds { get; set; } = [];
    public List<string> FavoriteRoomIds { get; set; } = [];
    public List<string> FavoriteWhisperIds { get; set; } = [];
    /// <summary>Unsent text per conversation. Kept in its own sealed file (<see cref="SettingsStore"/>), never in the settings.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, string> Drafts { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> LastReadAt { get; set; } = new(StringComparer.Ordinal);

    public const string LanguageGerman = "de";
    public const string LanguageEnglish = "en";

    public const string VoiceModeVad = "vad";
    public const string VoiceModePtt = "ptt";

    private static double Finite(double value, double fallback, double minimum, double maximum) =>
        double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;

    public AppSettings Clone() => new()
    {
        ServerUrl = ServerUrl,
        LastUsername = LastUsername,
        RememberMe = RememberMe,
        DesktopNotificationsEnabled = DesktopNotificationsEnabled,
        MessageSoundsEnabled = MessageSoundsEnabled,
        DoNotDisturb = DoNotDisturb,
        NotificationDisplaySeconds = NotificationDisplaySeconds,
        DownloadDirectory = DownloadDirectory,
        DownloadDirectoryName = DownloadDirectoryName,
        TrustedFingerprints = new Dictionary<string, string>(TrustedFingerprints, StringComparer.OrdinalIgnoreCase),
        InputDevice = InputDevice,
        OutputDevice = OutputDevice,
        VoiceMode = VoiceMode,
        PushToTalkKey = PushToTalkKey,
        InputGain = InputGain,
        VadThreshold = VadThreshold,
        OutputVolume = OutputVolume,
        MonitorInput = MonitorInput,
        Theme = Theme,
        Accent = Accent,
        FontScale = FontScale,
        Language = Language,
        ReduceMotion = ReduceMotion,
        NoKeychainNoticeDismissed = NoKeychainNoticeDismissed,
        UserVolumes = new Dictionary<string, double>(UserVolumes, StringComparer.OrdinalIgnoreCase),
        MutedRoomIds = [.. MutedRoomIds],
        MutedWhisperIds = [.. MutedWhisperIds],
        FavoriteRoomIds = [.. FavoriteRoomIds],
        FavoriteWhisperIds = [.. FavoriteWhisperIds],
        Drafts = new Dictionary<string, string>(Drafts, StringComparer.Ordinal),
        LastReadAt = new Dictionary<string, DateTimeOffset>(LastReadAt, StringComparer.Ordinal)
    };
}

public sealed record DownloadFolderChoice(string Location, string DisplayName);

public sealed record DownloadSaveResult(string FileName, string Location);

public sealed record NotificationReplyContext(
    string Target,
    Guid MessageId,
    bool IsWhisper,
    Guid? PeerUserId,
    bool IsPrivate);
