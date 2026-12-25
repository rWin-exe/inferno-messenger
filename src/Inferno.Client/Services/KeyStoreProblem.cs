namespace Inferno.Client.Services;

/// <summary>What is wrong with the file that holds this device's keys.</summary>
public enum KeyStoreProblem
{
    None,

    /// <summary>
    /// The file is there and cannot be read (or the account's entry in it
    /// is damaged). Nothing is written over it until the user decides.
    /// </summary>
    Unreadable,

    /// <summary>The last attempt to save it failed: changes live in memory only.</summary>
    NotWritable
}

/// <summary>The key store exists and could not be read. Never a reason to start an empty one.</summary>
public sealed class KeyStoreUnreadableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
