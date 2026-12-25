using System.Net;
using System.Net.Http.Json;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class BackupEndpointTests
{
    [Fact]
    public async Task An_administrator_can_take_and_list_database_snapshots()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using var created = await client.PostAsync("/api/admin/backups", null);
        created.EnsureSuccessStatusCode();
        var snapshot = await InfernoServerFactory.ReadJsonAsync<DatabaseBackupDto>(created);
        var listed = await client.GetFromJsonAsync<DatabaseBackupDto[]>("/api/admin/backups");

        Assert.NotNull(listed);
        Assert.Contains(listed, backup => backup.FileName == snapshot.FileName);
        Assert.True(snapshot.SizeBytes > 0);
        Assert.True(File.Exists(Path.Combine(factory.DataDirectory, "backups", snapshot.FileName)));
    }

    [Fact]
    public async Task Members_cannot_reach_the_snapshots()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member");
        using var client = factory.CreateClientWithToken(member.AccessToken);

        using var list = await client.GetAsync("/api/admin/backups");
        using var create = await client.PostAsync("/api/admin/backups", null);

        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
    }
}
