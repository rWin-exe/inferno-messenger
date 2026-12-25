using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Inferno.Server;

/// <summary>
/// Keeps the data directory private to the account the server runs as. On
/// Unix that is mode 0700/0600. On Windows the directory used to inherit the
/// parent's ACL, so after unpacking to e.g. <c>C:\Inferno</c> every local
/// account could read <c>secrets\jwt.key</c> and mint administrator tokens;
/// there the server now sets a protected ACL (no inheritance) that grants
/// access only to its own account, SYSTEM and the Administrators group.
/// </summary>
internal static class FileSystemSecurity
{
    public static void RestrictDirectory(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                RestrictDirectoryOnWindows(path);
                return;
            }

            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                              PlatformNotSupportedException or InvalidOperationException)
        {
            // Best effort: file systems without permissions (FAT, some network
            // shares) must not keep the server from starting.
        }
    }

    public static void RestrictFile(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                RestrictFileOnWindows(path);
                return;
            }

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                              PlatformNotSupportedException or InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Writes a file only this account can read, atomically: the content goes
    /// to a temporary file created with private permissions from the start,
    /// is flushed to disk and then renamed into place. A crash or full disk
    /// leaves the old file or the new one, never a truncated key.
    /// </summary>
    /// <param name="overwrite">False refuses to replace an existing file (no check-then-write race).</param>
    public static void WritePrivateFile(string path, ReadOnlySpan<byte> content, bool overwrite = true)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
                        ?? throw new InvalidOperationException($"'{path}' has no parent directory.");
        var temporary = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            RestrictFile(temporary);
            File.Move(temporary, fullPath, overwrite);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    public static void WritePrivateFile(string path, string content, bool overwrite = true) =>
        WritePrivateFile(path, Encoding.UTF8.GetBytes(content), overwrite);

    [SupportedOSPlatform("windows")]
    private static void RestrictDirectoryOnWindows(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var identity in PrivilegedIdentities())
        {
            security.AddAccessRule(new FileSystemAccessRule(
                identity,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictFileOnWindows(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var identity in PrivilegedIdentities())
        {
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<IdentityReference> PrivilegedIdentities()
    {
        using var current = WindowsIdentity.GetCurrent();
        if (current.User is { } user)
        {
            yield return user;
        }

        yield return new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        yield return new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
    }

    /// <summary>
    /// Creates a file readable by the owner only, lets <paramref name="write"/>
    /// fill it piece by piece and has it reach the disk before returning.
    /// Callers rename it into place afterwards: without the flush, a power
    /// failure right after the rename can leave an empty file under the final
    /// name on file systems that order the two freely.
    /// </summary>
    /// <returns>What <paramref name="write"/> returned.</returns>
    public static async Task<T> WriteDurableAsync<T>(string path, Func<Stream, Task<T>> write)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var stream = new FileStream(path, options);
        var result = await write(stream);
        await stream.FlushAsync();
        stream.Flush(flushToDisk: true);
        return result;
    }
}
