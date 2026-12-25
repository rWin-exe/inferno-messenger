namespace Inferno.Client.Models;

/// <summary>
/// The one rule for "this message is end-to-end encrypted". Two different
/// tests used to exist: the decryption path skipped blank ciphertext, while
/// the message view showed the lock for any non-null value. A server could
/// therefore send <c>encryptedContent: " "</c> next to plaintext of its
/// choice and have that plaintext shown as verified end-to-end encrypted.
/// </summary>
public static class MessageEncryption
{
    /// <summary>
    /// True when the message claims to be encrypted in any way. Such a
    /// message is only ever shown with the text its decryption produced,
    /// never with the server's plaintext.
    /// </summary>
    public static bool IsClaimed(string? encryptedContent) => encryptedContent is not null;
}
