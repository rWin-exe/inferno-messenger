using System.Net;
using System.Net.Http.Json;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class StorageAndRestoreTests
{
    /// <summary>
    /// The way back that docs/SELF-HOSTING.md describes: the data directory
    /// without its live database, plus one snapshot in the database's place.
    /// </summary>
    [Fact]
    public async Task A_server_restored_from_a_snapshot_carries_on_with_its_state()
    {
        var restored = Path.Combine(Path.GetTempPath(), $"inferno-it-restore-{Guid.NewGuid():N}");
        var file = Enumerable.Range(0, 50_000).Select(index => (byte)(index * 13)).ToArray();
        try
        {
            Guid roomId;
            Guid attachmentId;
            await using (var factory = new InfernoServerFactory())
            {
                var admin = await factory.RegisterFirstAdminAsync();
                using var client = factory.CreateClientWithToken(admin.AccessToken);
                roomId = (await TestHttp.GetChannelsAsync(client))[0].Id;
                await SendAsync(client, roomId, "vor der Sicherung");
                attachmentId = await UploadAsync(client, file);

                using var created = await client.PostAsync("/api/admin/backups", null);
                created.EnsureSuccessStatusCode();
                var snapshot = await InfernoServerFactory.ReadJsonAsync<DatabaseBackupDto>(created);

                await SendAsync(client, roomId, "nach der Sicherung");

                CopyDirectory(factory.DataDirectory, restored, skip: ["logs", "backups"]);
                foreach (var live in Directory.GetFiles(restored, "inferno.*"))
                {
                    // inferno.db, its -wal and -shm, and the instance lock.
                    File.Delete(live);
                }

                File.Copy(
                    Path.Combine(factory.DataDirectory, "backups", snapshot.FileName),
                    Path.Combine(restored, "inferno.db"));
            }

            await using var second = new InfernoServerFactory(dataDirectory: restored);
            using var anonymous = second.CreateClient();
            using var login = await anonymous.PostAsJsonAsync(
                "/api/auth/login",
                new LoginRequest("founder", "a-very-long-test-password"));
            login.EnsureSuccessStatusCode();
            var session = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(login);

            using var restoredClient = second.CreateClientWithToken(session.AccessToken);
            var history = (await restoredClient.GetFromJsonAsync<MessagePageDto>(
                $"/api/channels/{roomId}/messages?limit=50"))!.Messages;
            Assert.Equal(["vor der Sicherung"], history.Select(message => message.Content));

            // The attachment keys came along with the directory.
            using var download = await restoredClient.GetAsync($"/api/attachments/{attachmentId}");
            download.EnsureSuccessStatusCode();
            Assert.Equal(file, await download.Content.ReadAsByteArrayAsync());

            // And the restored server keeps writing.
            await SendAsync(restoredClient, roomId, "nach der Wiederherstellung");
        }
        finally
        {
            try
            {
                Directory.Delete(restored, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task A_member_cannot_store_more_than_the_server_allows()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Attachments:MaxStoredMegabytesPerMember"] = "1"
        });
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        await UploadAsync(client, new byte[700 * 1024]);
        using var refused = await PostFileAsync(client, new byte[700 * 1024]);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        Assert.Equal("attachment_storage_quota", await TestHttp.ReadErrorCodeAsync(refused));
    }

    [Fact]
    public async Task A_required_scan_without_a_scanner_rejects_every_upload()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Attachments:RequireScan"] = "true"
        });
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using var refused = await PostFileAsync(client, [1, 2, 3, 4]);

        Assert.False(refused.IsSuccessStatusCode);
        Assert.Equal("attachment_scan_failed", await TestHttp.ReadErrorCodeAsync(refused));
        Assert.False(Directory.Exists(Path.Combine(factory.DataDirectory, "attachments")) &&
                     Directory.GetFiles(Path.Combine(factory.DataDirectory, "attachments")).Length > 0);
    }

    private static async Task SendAsync(HttpClient client, Guid roomId, string text)
    {
        using var sent = await client.PostAsJsonAsync($"/api/channels/{roomId}/messages", new QuickReplyRequest(text));
        sent.EnsureSuccessStatusCode();
    }

    private static async Task<Guid> UploadAsync(HttpClient client, byte[] content)
    {
        using var uploaded = await PostFileAsync(client, content);
        uploaded.EnsureSuccessStatusCode();
        return (await InfernoServerFactory.ReadJsonAsync<AttachmentDto>(uploaded)).Id;
    }

    private static async Task<HttpResponseMessage> PostFileAsync(HttpClient client, byte[] content)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(content), "file", "datei.bin" }
        };
        return await client.PostAsync("/api/attachments", form);
    }

    private static void CopyDirectory(string source, string target, string[] skip)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            try
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
            catch (IOException)
            {
                // The instance lock is held exclusively; it is not restored anyway.
            }
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (!skip.Contains(name, StringComparer.Ordinal))
            {
                CopyDirectory(directory, Path.Combine(target, name), []);
            }
        }
    }
}
