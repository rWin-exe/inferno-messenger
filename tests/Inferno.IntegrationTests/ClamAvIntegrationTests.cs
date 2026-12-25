using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Uploads against a real clamd. The daemon runs with its own one-line
/// signature database, so it needs no network and no virus samples; it starts
/// in about a second. Without clamd installed the tests are skipped, unless
/// INFERNO_REQUIRE_CLAMD=1 (set in CI) turns a missing daemon into a failure.
/// </summary>
public sealed class ClamAvIntegrationTests
{
    [ClamdFact]
    public async Task An_infected_upload_is_rejected_and_a_clean_one_is_stored()
    {
        using var clamd = ClamdDaemon.Start();
        await using var factory = new InfernoServerFactory(ScannerSettings(clamd, requireScan: true));
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using (var clean = await UploadAsync(client, Encoding.ASCII.GetBytes("Einkaufsliste: Brot, Milch"), "liste.txt"))
        {
            Assert.True(clean.IsSuccessStatusCode, await clean.Content.ReadAsStringAsync());
        }

        var infected = Encoding.ASCII.GetBytes($"Vorspann {ClamdDaemon.Marker} Nachspann");
        using (var rejected = await UploadAsync(client, infected, "rechnung.txt"))
        {
            Assert.False(rejected.IsSuccessStatusCode);
            Assert.Equal("attachment_infected", await TestHttp.ReadErrorCodeAsync(rejected));
        }

        // Only the clean file reached the disk; the other one's temporary
        // file is gone as well.
        Assert.Single(Directory.GetFiles(Path.Combine(factory.DataDirectory, "attachments")));
    }

    [ClamdFact]
    public async Task Uploads_are_rejected_while_clamd_is_down_when_a_scan_is_required()
    {
        var clamd = ClamdDaemon.Start();
        await using var factory = new InfernoServerFactory(ScannerSettings(clamd, requireScan: true));
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using (var before = await UploadAsync(client, [1, 2, 3], "vorher.bin"))
        {
            Assert.True(before.IsSuccessStatusCode, await before.Content.ReadAsStringAsync());
        }

        clamd.Dispose();

        using var after = await UploadAsync(client, [4, 5, 6], "nachher.bin");
        Assert.False(after.IsSuccessStatusCode);
        Assert.Equal("attachment_scan_failed", await TestHttp.ReadErrorCodeAsync(after));
    }

    [ClamdTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_above_the_clamd_stream_limit_follows_RequireScan(bool requireScan)
    {
        // The daemon accepts at most 1 MiB, the server up to 25 MiB.
        using var clamd = ClamdDaemon.Start();
        await using var factory = new InfernoServerFactory(ScannerSettings(clamd, requireScan));
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using var response = await UploadAsync(client, new byte[2 * 1024 * 1024], "gross.bin");

        if (requireScan)
        {
            Assert.False(response.IsSuccessStatusCode);
            Assert.Equal("attachment_scan_failed", await TestHttp.ReadErrorCodeAsync(response));
        }
        else
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }
    }

    private static Dictionary<string, string?> ScannerSettings(ClamdDaemon clamd, bool requireScan) => new()
    {
        ["Inferno:Attachments:ClamAvHost"] = "127.0.0.1",
        ["Inferno:Attachments:ClamAvPort"] = clamd.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Inferno:Attachments:RequireScan"] = requireScan ? "true" : "false",
        ["Inferno:Attachments:ScanTimeoutSeconds"] = "10"
    };

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] content, string fileName)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(content), "file", fileName }
        };
        return await client.PostAsync("/api/attachments", form);
    }
}

/// <summary>A clamd process with a private configuration and signature database.</summary>
public sealed class ClamdDaemon : IDisposable
{
    /// <summary>Content the private database flags as malware.</summary>
    public const string Marker = "INFERNO-CLAMD-TEST-MARKER-5c1e9a";

    private readonly Process _process;
    private readonly string _directory;

    private ClamdDaemon(Process process, string directory, int port)
    {
        _process = process;
        _directory = directory;
        Port = port;
    }

    public int Port { get; }

    public static string? Executable { get; } = FindExecutable();

    public static ClamdDaemon Start()
    {
        var executable = Executable ?? throw new InvalidOperationException(
            "clamd is not installed (e.g. apt-get install clamav-daemon).");
        var directory = Path.Combine(Path.GetTempPath(), $"inferno-clamd-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "db");
        Directory.CreateDirectory(database);
        File.WriteAllText(
            Path.Combine(database, "inferno-test.ndb"),
            $"Inferno.Test.Marker:0:*:{Convert.ToHexString(Encoding.ASCII.GetBytes(Marker)).ToLowerInvariant()}\n");

        var port = FreePort();
        var configuration = Path.Combine(directory, "clamd.conf");
        File.WriteAllText(configuration, $"""
            Foreground yes
            TCPSocket {port}
            TCPAddr 127.0.0.1
            DatabaseDirectory {database}
            LogFile {Path.Combine(directory, "clamd.log")}
            StreamMaxLength 1M
            """);

        var process = Process.Start(new ProcessStartInfo(executable, $"--config-file={configuration}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("clamd did not start.");
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var daemon = new ClamdDaemon(process, directory, port);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (!daemon.Answers())
        {
            if (process.HasExited || DateTimeOffset.UtcNow > deadline)
            {
                var log = File.Exists(Path.Combine(directory, "clamd.log"))
                    ? File.ReadAllText(Path.Combine(directory, "clamd.log"))
                    : string.Empty;
                daemon.Dispose();
                throw new InvalidOperationException($"clamd did not come up.\n{log}");
            }

            Thread.Sleep(100);
        }

        return daemon;
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(10_000);
            }
        }
        catch (InvalidOperationException)
        {
        }

        _process.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private bool Answers()
    {
        try
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, Port);
            using var stream = client.GetStream();
            stream.Write("zPING\0"u8);
            var buffer = new byte[16];
            var read = stream.Read(buffer);
            return Encoding.ASCII.GetString(buffer, 0, read).StartsWith("PONG", StringComparison.Ordinal);
        }
        catch (SocketException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string? FindExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("INFERNO_CLAMD");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append("/usr/sbin")
            .Append("/usr/local/sbin")
            .Select(directory => Path.Combine(directory, "clamd"));
        return candidates.FirstOrDefault(File.Exists);
    }
}

internal static class ClamdRequirement
{
    public static string? SkipReason =>
        ClamdDaemon.Executable is null &&
        Environment.GetEnvironmentVariable("INFERNO_REQUIRE_CLAMD") != "1"
            ? "clamd ist nicht installiert (INFERNO_REQUIRE_CLAMD=1 erzwingt den Test)."
            : null;
}

public sealed class ClamdFactAttribute : FactAttribute
{
    public ClamdFactAttribute() => Skip = ClamdRequirement.SkipReason;
}

public sealed class ClamdTheoryAttribute : TheoryAttribute
{
    public ClamdTheoryAttribute() => Skip = ClamdRequirement.SkipReason;
}
