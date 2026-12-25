using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

/// <summary>
/// The server's state for an administrator, in plain words: one line when
/// everything works, else each failing background job with its reason and
/// since when. The server administration shows all of it under
/// "Serverzustand"; the shell shows a warning next to the crown while a job
/// fails, which stays until the job works again (a toast would be gone).
/// </summary>
/// <remarks>
/// One instance for the app, so that the shell and the administration show
/// the same state without each listening to the connection. It loads only
/// once an administrator's shell asked for it (<see cref="Watch"/>) and
/// forgets everything on <see cref="Clear"/>; in between it follows
/// <c>ServerStatusChanged</c> and reconnects (events missed while the
/// connection was down).
/// </remarks>
public sealed partial class ServerHealthViewModel : ObservableObject
{
    private readonly InfernoApiClient _api;
    private readonly Action<Action> _post;
    private bool _active;
    private int _generation;

    /// <param name="post">Runs an action on the UI thread; realtime events arrive on others.</param>
    public ServerHealthViewModel(InfernoApiClient api, RealtimeClient realtime, Action<Action> post)
    {
        _api = api;
        _post = post;
        realtime.ServerStatusChanged += _ => _post(Follow);
        realtime.Reconnected += () => _post(Follow);
    }

    /// <summary>A state has been loaded and the section can be shown.</summary>
    [ObservableProperty]
    public partial bool IsKnown { get; private set; }

    [ObservableProperty]
    public partial bool HasProblems { get; private set; }

    /// <summary>The one line while everything works („Alles in Ordnung · letztes Backup heute 03:12“).</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = string.Empty;

    /// <summary>One sentence per failing job: what, since when and why.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> Problems { get; private set; } = [];

    /// <summary>The newest database snapshot, shown next to the problems.</summary>
    [ObservableProperty]
    public partial string LastBackupText { get; private set; } = string.Empty;

    /// <summary>Version and free space of the server (the uptime is in the administration's footer).</summary>
    [ObservableProperty]
    public partial string FactsText { get; private set; } = string.Empty;

    /// <summary>What the warning in the shell says; empty while everything works.</summary>
    [ObservableProperty]
    public partial string ShellHint { get; private set; } = string.Empty;

    /// <summary>
    /// An administrator is signed in: loads the state now and after every
    /// change. Failures go to the log; the old state stays until a later
    /// load works.
    /// </summary>
    public void Watch()
    {
        _active = true;
        _ = RefreshQuietlyAsync();
    }

    /// <summary>
    /// Loads the state again (the administration opened); on the UI thread.
    /// Throws what the request throws. Applied only while
    /// <see cref="Watch"/> holds.
    /// </summary>
    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        var status = await _api.GetServerStatusAsync();
        // An older request that finished later must not undo a newer one,
        // nor bring the state back after a sign-out.
        if (generation == _generation && _active)
        {
            Apply(status);
        }
    }

    /// <summary>Forgets the state: signed out, or no longer an administrator.</summary>
    public void Clear()
    {
        _active = false;
        _generation++;
        IsKnown = false;
        HasProblems = false;
        Summary = string.Empty;
        Problems = [];
        LastBackupText = string.Empty;
        FactsText = string.Empty;
        ShellHint = string.Empty;
    }

    private void Follow()
    {
        if (_active)
        {
            _ = RefreshQuietlyAsync();
        }
    }

    private async Task RefreshQuietlyAsync()
    {
        try
        {
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not load the server status.");
        }
    }

    private void Apply(ServerStatusDto status)
    {
        var texts = Describe(status, DateTimeOffset.Now);
        Problems = texts.Problems;
        HasProblems = texts.Problems.Count > 0;
        Summary = texts.Summary;
        LastBackupText = texts.LastBackup;
        FactsText = texts.Facts;
        ShellHint = texts.ShellHint;
        IsKnown = true;
    }

    /// <summary>What the views show for <paramref name="status"/>, as of <paramref name="now"/>.</summary>
    internal static ServerHealthTexts Describe(ServerStatusDto status, DateTimeOffset now)
    {
        var failing = status.Jobs.Where(job => job.State == ServerJobStates.Failing).ToArray();
        var backupOff = status.Jobs.Any(job => job.Id == ServerJobIds.Backup && job.State == ServerJobStates.Off);
        string[] problems = [.. failing.Select(job => DescribeProblem(job, now))];
        var summary = string.Join(
            " · ",
            new[]
            {
                AppLocalization.Translate("Alles in Ordnung"),
                status.LastBackupAt is { } backup
                    ? AppLocalization.Format("letztes Backup {0}", When(backup, now))
                    : AppLocalization.Translate("noch kein Backup"),
                backupOff ? AppLocalization.Translate("automatische Backups sind aus") : null
            }.OfType<string>());
        var lastBackup = status.LastBackupAt is { } last
            ? AppLocalization.Format("Letztes erfolgreiches Backup: {0}", When(last, now))
            : AppLocalization.Translate("Noch kein erfolgreiches Backup.");
        var facts = AppLocalization.Format("Version {0}", status.Version) +
                    (status.DataFreeBytes is { } free
                        ? AppLocalization.Format(" · {0} frei", DatabaseBackupItemViewModel.FormatSize(free))
                        : string.Empty);
        var shellHint = problems.Length switch
        {
            0 => string.Empty,
            1 => problems[0],
            _ => AppLocalization.Format("{0} Serverdienste haben Probleme. Details in der Serververwaltung.", problems.Length)
        };
        return new ServerHealthTexts(summary, problems, lastBackup, facts, shellHint);
    }

    /// <summary>For example „Das Backup ist seit gestern 22:10 fehlgeschlagen: Kein Platz auf dem Datenträger.“</summary>
    private static string DescribeProblem(ServerJobStatusDto job, DateTimeOffset now)
    {
        var since = When(job.FailingSince ?? now, now);
        var reason = DescribeReason(job.FailureCode);
        return job.Id switch
        {
            ServerJobIds.Backup => AppLocalization.Format("Das Backup ist seit {0} fehlgeschlagen: {1}", since, reason),
            ServerJobIds.Retention => AppLocalization.Format("Das Aufräumen alter Nachrichten und Anmeldungen schlägt seit {0} fehl: {1}", since, reason),
            ServerJobIds.DisappearingMessages => AppLocalization.Format("Das Löschen abgelaufener Nachrichten schlägt seit {0} fehl: {1}", since, reason),
            ServerJobIds.AttachmentKeyRotation => AppLocalization.Format("Das Erneuern des Schlüssels für Anhänge schlägt seit {0} fehl: {1}", since, reason),
            ServerJobIds.CertificateRenewal => AppLocalization.Format("Das Erneuern des Serverzertifikats schlägt seit {0} fehl: {1}", since, reason),
            ServerJobIds.MalwareScanner => AppLocalization.Format("Die Virenprüfung für Anhänge funktioniert seit {0} nicht: {1}", since, reason),
            ServerJobIds.DiskSpace => AppLocalization.Format("Auf dem Server wird seit {0} der Platz knapp: {1}", since, reason),
            ServerJobIds.VoiceRelay => AppLocalization.Format("Voice funktioniert seit {0} nicht: {1}", since, reason),
            _ => AppLocalization.Format("Ein Serverdienst ({0}) schlägt seit {1} fehl: {2}", job.Id, since, reason)
        };
    }

    private static string DescribeReason(string? code) => AppLocalization.Translate(code switch
    {
        ServerJobFailures.DiskFull => "Kein Platz auf dem Datenträger.",
        ServerJobFailures.NoPermission => "Der Server darf dort nicht schreiben (Zugriffsrechte).",
        ServerJobFailures.DatabaseBusy => "Die Datenbank war gesperrt.",
        ServerJobFailures.DatabaseDamaged => "Die Datenbank ist beschädigt.",
        ServerJobFailures.IoError => "Lesen oder Schreiben auf dem Datenträger ist fehlgeschlagen.",
        ServerJobFailures.Timeout => "Zeitüberschreitung.",
        ServerJobFailures.CryptoError => "Ein Schlüssel oder Zertifikat ließ sich nicht verarbeiten.",
        ServerJobFailures.ScannerUnreachable => "Der Virenscanner ist nicht erreichbar.",
        ServerJobFailures.ScannerError => "Der Virenscanner hat einen Fehler gemeldet.",
        ServerJobFailures.ScannerMissing => "Die Prüfung ist Pflicht, aber kein Virenscanner ist eingerichtet. Uploads werden abgelehnt.",
        ServerJobFailures.DiskLow => "Weniger frei als eingestellt; neue Anhänge werden abgelehnt.",
        ServerJobFailures.RotationIncomplete => "Einige Anhänge ließen sich nicht neu verschlüsseln.",
        ServerJobFailures.VoiceSocket => "Der Voice-Anschluss des Servers meldet ständig Fehler.",
        _ => "Unerwarteter Fehler. Details stehen im Server-Log."
    });

    /// <summary>„heute 03:12“, „gestern 22:10“, else the date.</summary>
    internal static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        var today = now.ToLocalTime().Date;
        var time = local.ToString("HH:mm", CultureInfo.CurrentCulture);
        if (local.Date == today)
        {
            return AppLocalization.Format("heute {0}", time);
        }

        return local.Date == today.AddDays(-1)
            ? AppLocalization.Format("gestern {0}", time)
            : local.ToString("dd.MM.yyyy", CultureInfo.CurrentCulture);
    }

    /// <summary>„3 h 12 min“, „einem Tag“, „5 Tagen“ (after „Server läuft seit“).</summary>
    internal static string FormatUptime(TimeSpan uptime) => (int)uptime.TotalDays switch
    {
        >= 2 => AppLocalization.Format("{0} Tagen", (int)uptime.TotalDays),
        1 => AppLocalization.Translate("einem Tag"),
        _ when uptime.TotalHours >= 1 => $"{(int)uptime.TotalHours} h {uptime.Minutes} min",
        _ => $"{uptime.Minutes} min"
    };
}

/// <param name="Summary">The one line while everything works.</param>
/// <param name="Problems">One sentence per failing job.</param>
/// <param name="LastBackup">The newest snapshot, shown next to the problems.</param>
/// <param name="Facts">Version and free space.</param>
/// <param name="ShellHint">What the warning in the shell says; empty while everything works.</param>
internal sealed record ServerHealthTexts(
    string Summary,
    IReadOnlyList<string> Problems,
    string LastBackup,
    string Facts,
    string ShellHint);
