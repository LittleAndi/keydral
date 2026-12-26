namespace Keydral.Encryption;

/// <summary>
/// A stored value cannot be decrypted. The message is for the application log, not for clients.
/// It contains identifiers only.
/// </summary>
public sealed class SecretDecryptionException : Exception
{
    /// <summary>
    /// Constructor.
    /// </summary>
    public SecretDecryptionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
