using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Services;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Attachments through the real endpoints and the app's own client: files of
/// several megabytes go up and come back as streams, and a stored file that
/// is no longer what was uploaded never reaches a client whole.
/// </summary>
public sealed class AttachmentTransferTests
{
    [Fact]
    public async Task A_file_of_several_megabytes_comes_back_as_it_was_uploaded()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var content = RandomNumberGenerator.GetBytes((5 * 1024 * 1024) + 12345);

        // A form field in front of the file does not get in the way.
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Urlaub"), "note" },
            { new ByteArrayContent(content), "file", "urlaub.bin" }
        };
        using var uploaded = await client.PostAsync("/api/attachments", form);
        uploaded.EnsureSuccessStatusCode();
        var attachment = await InfernoServerFactory.ReadJsonAsync<AttachmentDto>(uploaded);
        Assert.Equal(content.Length, attachment.Size);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), attachment.Sha256);

        // On disk: the encrypted blocks and nothing else.
        var stored = Assert.Single(Directory.GetFiles(Path.Combine(factory.DataDirectory, "attachments")));
        Assert.Equal(
            AttachmentAtRestCrypto.HeaderLength + ChunkedAead.EncryptedLength(content.Length),
            new FileInfo(stored).Length);

        using var download = await client.GetAsync($"/api/attachments/{attachment.Id}");
        download.EnsureSuccessStatusCode();
        Assert.Equal(content.Length, download.Content.Headers.ContentLength);
        Assert.Equal("application/octet-stream", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("urlaub.bin", download.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(content, await download.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task The_app_uploads_and_downloads_a_large_file_unchanged()
    {
        await using var factory = new InfernoServerFactory();
        await factory.RegisterFirstAdminAsync();
        using var device = await ClientDevice.SignInAsync(factory, "founder");
        var folder = Directory.CreateDirectory(Path.Combine(device.Directory, "dateien")).FullName;
        var source = Path.Combine(folder, "quelle.bin");
        var target = Path.Combine(folder, "ziel.bin");
        var content = RandomNumberGenerator.GetBytes((3 * 1024 * 1024) + 1);
        await File.WriteAllBytesAsync(source, content);

        var attachment = await device.Api.UploadAttachmentAsync(source);
        await device.Api.DownloadAttachmentAsync(attachment.Id, target, attachment.Sha256);

        Assert.Equal(content, await File.ReadAllBytesAsync(target));
    }

    [Theory]
    [InlineData(100)]
    [InlineData((2 * 1024 * 1024) + 7)]
    public async Task A_stored_file_swapped_for_another_never_reaches_a_client_whole(int size)
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var original = await UploadAsync(client, RandomNumberGenerator.GetBytes(size));
        var other = await UploadAsync(client, RandomNumberGenerator.GetBytes(size));

        // Someone with access to the data directory puts one file in the
        // other's place: it opens with the server's key, but it is not what
        // was uploaded under this ID.
        File.Copy(await StoredPathAsync(factory, other.Id), await StoredPathAsync(factory, original.Id), overwrite: true);

        var received = new MemoryStream();
        var failure = await Record.ExceptionAsync(async () =>
        {
            using var response = await client.GetAsync(
                $"/api/attachments/{original.Id}",
                HttpCompletionOption.ResponseHeadersRead);
            await using var body = await response.Content.ReadAsStreamAsync();
            await body.CopyToAsync(received);
        });
        Assert.NotNull(failure);
        Assert.True(received.Length < size, $"{received.Length} of {size} bytes arrived.");

        // The app gets no file at all; not one it would have to find wrong
        // with its own check.
        using var device = await ClientDevice.SignInAsync(factory, "founder");
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(device.Directory, "dateien")).FullName, "download.bin");
        var refused = await Record.ExceptionAsync(() =>
            device.Api.DownloadAttachmentAsync(original.Id, target, original.Sha256));
        Assert.NotNull(refused);
        Assert.IsNotType<ApiException>(refused);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task An_upload_without_a_length_is_refused_once_it_outgrows_the_limit()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            // Smallest allowed value: 1 MiB.
            ["Inferno:Limits:MaxAttachmentBytes"] = "1048576"
        });
        var admin = await factory.RegisterFirstAdminAsync();

        // The default test client buffers request bodies (to follow
        // redirects) and would announce the length after all.
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", admin.AccessToken);
        using var form = new MultipartFormDataContent
        {
            { new StreamContent(new UnseekableStream(new byte[3 * 512 * 1024])), "file", "gross.bin" }
        };
        Assert.Null(form.Headers.ContentLength);

        using var response = await client.PostAsync("/api/attachments", form);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal("attachment_too_large", await TestHttp.ReadErrorCodeAsync(response));
        Assert.Empty(Directory.GetFiles(Path.Combine(factory.DataDirectory, "attachments")));
    }

    private static async Task<AttachmentDto> UploadAsync(HttpClient client, byte[] content)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(content), "file", "datei.bin" }
        };
        using var uploaded = await client.PostAsync("/api/attachments", form);
        uploaded.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<AttachmentDto>(uploaded);
    }

    private static async Task<string> StoredPathAsync(InfernoServerFactory factory, Guid attachmentId)
    {
        await using var db = await factory.Services
            .GetRequiredService<IDbContextFactory<InfernoDbContext>>()
            .CreateDbContextAsync();
        var storageName = await db.Attachments.AsNoTracking()
            .Where(item => item.Id == attachmentId)
            .Select(item => item.StorageName)
            .SingleAsync();
        return Path.Combine(factory.DataDirectory, "attachments", storageName);
    }

    /// <summary>A body whose length is only known once it has been read.</summary>
    private sealed class UnseekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }
}
