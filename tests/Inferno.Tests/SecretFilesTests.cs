using Inferno.Server;
using Inferno.Server.Security;
using Xunit;

namespace Inferno.Tests;

public sealed class SecretFilesTests : IDisposable
{
    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), $"inferno-secrets-{Guid.NewGuid():N}");

    public SecretFilesTests() => Directory.CreateDirectory(_dataDirectory);

    [Fact]
    public void A_secret_is_created_once_and_read_back_unchanged()
    {
        var first = SecretFiles.LoadOrCreateSecret(_dataDirectory, "test.key");
        var second = SecretFiles.LoadOrCreateSecret(_dataDirectory, "test.key");

        Assert.Equal(32, first.Length);
        Assert.Equal(first, second);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(_dataDirectory, "secrets", "test.key")));
        }
    }

    [Fact]
    public void A_damaged_secret_stops_the_start_instead_of_being_replaced()
    {
        var path = Path.Combine(_dataDirectory, "secrets", "recovery-codes.key");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);

        var error = Assert.Throws<InvalidOperationException>(() =>
            SecretFiles.LoadOrCreateSecret(_dataDirectory, "recovery-codes.key"));

        Assert.Contains("damaged", error.Message, StringComparison.Ordinal);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
    }

    [Fact]
    public void A_private_write_replaces_atomically_and_can_refuse_to_overwrite()
    {
        var path = Path.Combine(_dataDirectory, "file.bin");
        FileSystemSecurity.WritePrivateFile(path, [1]);
        FileSystemSecurity.WritePrivateFile(path, [2, 3]);

        Assert.Equal([2, 3], File.ReadAllBytes(path));
        Assert.ThrowsAny<IOException>(() => FileSystemSecurity.WritePrivateFile(path, [4], overwrite: false));
        Assert.Equal([2, 3], File.ReadAllBytes(path));
        // No temporary files are left behind.
        Assert.Single(Directory.EnumerateFiles(_dataDirectory));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
