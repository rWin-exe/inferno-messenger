using System.Net;
using System.Net.Http.Json;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class ServerStatusTests
{
    [Fact]
    public async Task Members_get_403_and_administrators_see_the_jobs_of_this_server()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member");
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);

        using var refused = await memberClient.GetAsync("/api/admin/status");
        var status = await adminClient.GetFromJsonAsync<ServerStatusDto>("/api/admin/status");

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.NotNull(status);
        Assert.Equal(InfernoInfo.Version, status.Version);
        Assert.True(status.Uptime >= TimeSpan.Zero);
        var ids = status.Jobs.Select(job => job.Id).ToArray();
        Assert.Contains(ServerJobIds.Backup, ids);
        Assert.Contains(ServerJobIds.Retention, ids);
        Assert.Contains(ServerJobIds.DisappearingMessages, ids);
        Assert.Contains(ServerJobIds.AttachmentKeyRotation, ids);
        Assert.Contains(ServerJobIds.DiskSpace, ids);
        Assert.Contains(ServerJobIds.VoiceRelay, ids);
        // Neither HTTPS nor a malware scanner is configured here: nothing to watch.
        Assert.DoesNotContain(ServerJobIds.CertificateRenewal, ids);
        Assert.DoesNotContain(ServerJobIds.MalwareScanner, ids);
        Assert.Null(status.LastBackupAt);
    }

    [Fact]
    public async Task A_failed_backup_reaches_the_administrator_at_once_and_clears_when_a_backup_works()
    {
        // A file where the backup folder should be: no snapshot can be written.
        var blocked = Path.Combine(Path.GetTempPath(), $"inferno-it-blocked-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(blocked, "in the way");
        try
        {
            await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
            {
                ["Inferno:Backup:Directory"] = blocked
            });
            var admin = await factory.RegisterFirstAdminAsync();
            var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member");
            using var client = factory.CreateClientWithToken(admin.AccessToken);
            await using var adminHub = new HubParticipant(factory, admin.AccessToken);
            await using var memberHub = new HubParticipant(factory, member.AccessToken);
            var failing = adminHub.Expect<ServerJobStatusDto>(
                RealtimeNames.ClientEvents.ServerStatusChanged,
                job => job.Id == ServerJobIds.Backup && job.State == ServerJobStates.Failing);
            var recovered = adminHub.Expect<ServerJobStatusDto>(
                RealtimeNames.ClientEvents.ServerStatusChanged,
                job => job.Id == ServerJobIds.Backup && job.State == ServerJobStates.Ok);
            var seenByMember = memberHub.Expect<ServerJobStatusDto>(RealtimeNames.ClientEvents.ServerStatusChanged);
            await adminHub.StartAsync();
            await memberHub.StartAsync();

            using (var refused = await client.PostAsync("/api/admin/backups", null))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
                // The kind of failure, not the path or the exception's text.
                var body = await refused.Content.ReadAsStringAsync();
                Assert.Contains("\"code\":\"backup_failed\"", body, StringComparison.Ordinal);
                Assert.Contains("Reading or writing on the disk failed.", body, StringComparison.Ordinal);
                Assert.DoesNotContain(blocked, body, StringComparison.Ordinal);
            }

            var told = await failing.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(ServerJobFailures.IoError, told.FailureCode);
            var job = await BackupJobAsync(client);
            Assert.Equal(ServerJobStates.Failing, job.State);
            Assert.Equal(ServerJobFailures.IoError, job.FailureCode);
            Assert.Equal(1, job.ConsecutiveFailures);
            Assert.NotNull(job.FailingSince);
            Assert.DoesNotContain(blocked, job.FailureMessage, StringComparison.Ordinal);

            File.Delete(blocked);
            using var created = await client.PostAsync("/api/admin/backups", null);
            created.EnsureSuccessStatusCode();
            var snapshot = await InfernoServerFactory.ReadJsonAsync<DatabaseBackupDto>(created);

            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var status = await client.GetFromJsonAsync<ServerStatusDto>("/api/admin/status");
            var backup = Assert.Single(status!.Jobs, item => item.Id == ServerJobIds.Backup);
            Assert.Equal(ServerJobStates.Ok, backup.State);
            Assert.Null(backup.FailingSince);
            Assert.Equal(snapshot.CreatedAt, status.LastBackupAt);
            // The last failure stays visible after the recovery.
            Assert.Equal(ServerJobFailures.IoError, backup.FailureCode);

            // Both changes went out before this point; a member saw neither.
            Assert.False(seenByMember.Task.IsCompleted);
        }
        finally
        {
            Remove(blocked);
        }
    }

    [Fact]
    public async Task The_administrator_app_shows_a_failing_backup_until_one_works_without_being_reopened()
    {
        var blocked = Path.Combine(Path.GetTempPath(), $"inferno-it-blocked-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(blocked, "in the way");
        try
        {
            await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
            {
                ["Inferno:Backup:Directory"] = blocked
            });
            await factory.RegisterFirstAdminAsync("anna");
            using var anna = await ClientDevice.SignInAsync(factory, "anna");
            await using var realtime = new RealtimeClient(anna.Api, new ServerTrust())
            {
                HandlerOverride = () => factory.Server.CreateHandler()
            };
            realtime.Configure(factory.Server.BaseAddress);
            var health = new ServerHealthViewModel(anna.Api, realtime, action => action());
            await realtime.ConnectAsync();

            health.Watch();
            await UntilAsync(() => health.IsKnown);
            Assert.False(health.HasProblems);
            Assert.StartsWith("Alles in Ordnung · noch kein Backup", health.Summary, StringComparison.Ordinal);
            Assert.Empty(health.ShellHint);

            var refused = await Assert.ThrowsAsync<ApiException>(() => anna.Api.CreateDatabaseBackupAsync());
            Assert.Equal("backup_failed", refused.Code);
            Assert.Equal("Das Backup ist fehlgeschlagen. Den Grund zeigt „Serverzustand“.", ErrorMessages.For(refused));

            // Only the event tells the app; nothing here loads the status again.
            await UntilAsync(() => health.HasProblems);
            var problem = Assert.Single(health.Problems);
            Assert.StartsWith("Das Backup ist seit heute ", problem, StringComparison.Ordinal);
            Assert.EndsWith(": Lesen oder Schreiben auf dem Datenträger ist fehlgeschlagen.", problem, StringComparison.Ordinal);
            Assert.Equal(problem, health.ShellHint);
            Assert.Equal("Noch kein erfolgreiches Backup.", health.LastBackupText);

            File.Delete(blocked);
            await anna.Api.CreateDatabaseBackupAsync();

            await UntilAsync(() => !health.HasProblems);
            Assert.StartsWith("Alles in Ordnung · letztes Backup heute ", health.Summary, StringComparison.Ordinal);
            Assert.Empty(health.ShellHint);

            // Signed out: the next account on this device does not see it.
            health.Clear();
            Assert.False(health.IsKnown);
            Assert.Empty(health.Summary);
        }
        finally
        {
            Remove(blocked);
        }
    }

    /// <summary>The blocking file, or the backup folder a test made in its place.</summary>
    private static void Remove(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
        else
        {
            File.Delete(path);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The app did not get there in time.");
            await Task.Delay(50);
        }
    }

    private static async Task<ServerJobStatusDto> BackupJobAsync(HttpClient client)
    {
        var status = await client.GetFromJsonAsync<ServerStatusDto>("/api/admin/status");
        return Assert.Single(status!.Jobs, job => job.Id == ServerJobIds.Backup);
    }
}
