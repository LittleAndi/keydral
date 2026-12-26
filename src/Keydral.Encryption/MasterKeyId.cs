using System.Security.Cryptography;

namespace Keydral.Encryption;

/// <summary>
/// Identifies a master key without revealing it.
/// </summary>
public static class MasterKeyId
{
    private static ReadOnlySpan<byte> Label => "keydral/master-key-id/v1"u8;

    /// <summary>
    /// Derive the ID from the key itself: the first 128 bits of HMAC-SHA256 with the key over a fixed label.
    /// The same key always has the same ID, wherever it is stored. The key cannot be calculated from the ID,
    /// so the ID can be stored and logged.
    /// </summary>
    public static Guid Derive(ReadOnlySpan<byte> masterKey)
    {
        if (masterKey.IsEmpty)
            throw new ArgumentException("Master key cannot be empty", nameof(masterKey));

        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(masterKey, Label, hash);
        return new Guid(hash[..16], bigEndian: true);
    }
}
