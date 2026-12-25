namespace Inferno.Server.Security;

/// <summary>
/// <c>--export-attachment-keys &lt;file&gt;</c> and
/// <c>--import-attachment-keys &lt;file&gt;</c>: operator commands for a stopped
/// server (the data directory lock keeps them away from a running one).
/// </summary>
public static class AttachmentKeyCommands
{
    public const string ExportOption = "--export-attachment-keys";
    public const string ImportOption = "--import-attachment-keys";
    public const string PassphraseVariable = "INFERNO_KEY_BACKUP_PASSPHRASE";

    public static bool IsCommand(IReadOnlyList<string> arguments) =>
        arguments.Any(argument => IsOption(argument, ExportOption) || IsOption(argument, ImportOption));

    /// <param name="configuredPassphrase">Inferno:Attachments:KeyBackupPassphrase, used when the variable is unset.</param>
    /// <param name="prompt">Asks for the passphrase when neither is set; null when there is no terminal.</param>
    public static int Run(
        IReadOnlyList<string> arguments,
        string dataDirectory,
        string? configuredPassphrase,
        Func<string, string?>? prompt,
        TextWriter output,
        TextWriter error)
    {
        var export = FindValue(arguments, ExportOption);
        var import = FindValue(arguments, ImportOption);
        if ((export is null) == (import is null) || string.IsNullOrWhiteSpace(export ?? import))
        {
            error.WriteLine($"Usage: Inferno.Server {ExportOption} <file>");
            error.WriteLine($"       Inferno.Server {ImportOption} <file>");
            error.WriteLine($"The passphrase comes from {PassphraseVariable}, Inferno:Attachments:KeyBackupPassphrase or a prompt.");
            return 2;
        }

        var environmentPassphrase = Environment.GetEnvironmentVariable(PassphraseVariable);
        var passphrase = !string.IsNullOrEmpty(environmentPassphrase)
            ? environmentPassphrase
            : !string.IsNullOrEmpty(configuredPassphrase) ? configuredPassphrase : null;
        try
        {
            return export is not null
                ? Export(export, dataDirectory, passphrase, prompt, output, error)
                : Import(import!, dataDirectory, passphrase, prompt, output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static int Export(
        string file,
        string dataDirectory,
        string? passphrase,
        Func<string, string?>? prompt,
        TextWriter output,
        TextWriter error)
    {
        var keys = AttachmentKeyRing.ReadKeySet(dataDirectory);
        if (keys is null)
        {
            error.WriteLine($"There are no attachment keys in {Path.Combine(dataDirectory, "secrets")}.");
            return 1;
        }

        if (File.Exists(file))
        {
            error.WriteLine($"{file} already exists; choose another file name.");
            return 1;
        }

        if (passphrase is null)
        {
            passphrase = prompt?.Invoke("Passphrase for the backup: ");
            if (passphrase is not null && prompt!("Repeat the passphrase: ") != passphrase)
            {
                error.WriteLine("The passphrases do not match.");
                return 2;
            }
        }

        if (passphrase is null || passphrase.Length < AttachmentKeyBackup.MinPassphraseLength)
        {
            error.WriteLine($"A passphrase of at least {AttachmentKeyBackup.MinPassphraseLength} characters is required.");
            return 2;
        }

        var content = AttachmentKeyBackup.Create(keys, passphrase, DateTimeOffset.UtcNow);
        var directory = Path.GetDirectoryName(Path.GetFullPath(file));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            // Private from the first byte and never over an existing file,
            // even one that appeared after the check above.
            FileSystemSecurity.WritePrivateFile(file, content, overwrite: false);
        }
        catch (IOException) when (File.Exists(file))
        {
            error.WriteLine($"{file} already exists; choose another file name.");
            return 1;
        }

        output.WriteLine($"Exported {keys.All.Count()} attachment key(s) to {file}.");
        output.WriteLine("Keep the file and the passphrase apart: together they decrypt every stored attachment.");
        output.WriteLine("Export again after each key rotation, or set Inferno:Attachments:KeyBackupPassphrase for an automatic copy.");
        return 0;
    }

    private static int Import(
        string file,
        string dataDirectory,
        string? passphrase,
        Func<string, string?>? prompt,
        TextWriter output,
        TextWriter error)
    {
        if (!File.Exists(file))
        {
            error.WriteLine($"{file} does not exist.");
            return 1;
        }

        passphrase ??= prompt?.Invoke("Passphrase of the backup: ");
        if (string.IsNullOrEmpty(passphrase))
        {
            error.WriteLine("The passphrase of the backup is required.");
            return 2;
        }

        AttachmentKeySet backup;
        try
        {
            backup = AttachmentKeyBackup.Open(File.ReadAllText(file), passphrase);
        }
        catch (AttachmentKeyBackupException exception)
        {
            error.WriteLine(exception.Message);
            return 1;
        }

        var (restored, added) = AttachmentKeyRing.Import(dataDirectory, backup);
        output.WriteLine(restored
            ? $"Restored {added} attachment key(s) into {Path.Combine(dataDirectory, "secrets")}."
            : added == 0
                ? "The key ring already has every key of the backup."
                : $"Added {added} key(s) from the backup to the key ring; they are used to decrypt only.");
        return 0;
    }

    private static string? FindValue(IReadOnlyList<string> arguments, string option)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            if (IsOption(arguments[index], option))
            {
                var value = index + 1 < arguments.Count ? arguments[index + 1] : null;
                return value is null || value.StartsWith("--", StringComparison.Ordinal) ? string.Empty : value;
            }
        }

        return null;
    }

    private static bool IsOption(string argument, string option) =>
        string.Equals(argument, option, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads a passphrase from the terminal without echoing it.</summary>
    public static string? ReadHiddenLine(string label)
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }

        Console.Error.Write(label);
        var value = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return value.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0)
                {
                    value.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                value.Append(key.KeyChar);
            }
        }
    }
}
