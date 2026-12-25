using System.Text.Json;
using Inferno.Client.Services.Keychain;

namespace Inferno.Client.Services;

public sealed class SessionStore(AppPaths paths)
{
    private const string Purpose = "inferno-session";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public PersistedSession? Load()
    {
        try
        {
            if (!File.Exists(paths.SessionFile))
            {
                return null;
            }

            var json = File.ReadAllText(paths.SessionFile);
            var envelope = JsonSerializer.Deserialize<SessionEnvelope>(json, JsonOptions);
            if (envelope is null || string.IsNullOrWhiteSpace(envelope.Payload))
            {
                return null;
            }

            var payload = ProtectedFiles.Open(paths, envelope.Protection, envelope.Payload, Purpose);
            if (payload is null)
            {
                ClientLog.Warning("The saved session could not be opened with the key from the system keychain; the user has to sign in again.");
                return null;
            }

            var session = JsonSerializer.Deserialize<PersistedSession>(payload, JsonOptions);
            if (!IsUsable(session))
            {
                return null;
            }

            if (string.Equals(envelope.Protection, ProtectedFiles.Plain, StringComparison.Ordinal) && paths.KeyProtector is not null)
            {
                // Written before there was a keychain: sealed now. Should
                // that fail, the file stays as it is; its token is still good.
                try
                {
                    Write(session!);
                }
                catch (Exception exception)
                {
                    ClientLog.Warning(exception, "Could not seal the saved session yet.");
                }
            }

            return session;
        }
        catch (KeychainUnavailableException exception)
        {
            // The file stays: with the keychain back, the next start signs in.
            ClientLog.Warning(exception, "The system keychain gives no key for the saved session; the user has to sign in again.");
            return null;
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not load the persisted session; the user has to sign in again.");
            return null;
        }
    }

    public void Save(PersistedSession session)
    {
        try
        {
            Write(session);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not save the session; sign-in will not persist.");
            ForgetStaleSession();
        }
    }

    private void Write(PersistedSession session)
    {
        var (protection, payload) = ProtectedFiles.Seal(paths, JsonSerializer.Serialize(session, JsonOptions), Purpose);
        var json = JsonSerializer.Serialize(new SessionEnvelope { Protection = protection, Payload = payload }, JsonOptions);
        paths.WritePrivateFile(paths.SessionFile, json);
    }

    /// <summary>
    /// The file still holds the previous refresh token, which the rotation
    /// has just spent. Presenting it at the next start looks like token
    /// theft to the server and ends the sessions of every device; without
    /// the file, only this device has to sign in again.
    /// </summary>
    private void ForgetStaleSession()
    {
        try
        {
            File.Delete(paths.SessionFile);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not remove the outdated session file either.");
        }
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(paths.SessionFile))
            {
                File.Delete(paths.SessionFile);
            }
        }
        catch (Exception exception)
        {
            // Security relevant: the refresh token would survive a logout.
            ClientLog.Error(exception, "Could not delete the session file on sign-out.");
        }
    }

    private static bool IsUsable(PersistedSession? session) =>
        session is not null &&
        !string.IsNullOrWhiteSpace(session.ServerUrl) &&
        !string.IsNullOrWhiteSpace(session.RefreshToken);

    private sealed class SessionEnvelope
    {
        public string? Protection { get; set; }
        public string Payload { get; set; } = string.Empty;
    }
}
