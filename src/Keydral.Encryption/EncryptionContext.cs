using System.Buffers.Binary;
using System.Text;

namespace Keydral.Encryption;

/// <summary>
/// The version of a secret that an encrypted value belongs to. The value can only be decrypted for the
/// same secret and version.
/// </summary>
public sealed class EncryptionContext
{
    /// <summary>
    /// Version of the format below. A change of the format needs a new number.
    /// </summary>
    private const byte FormatVersion = 1;

    private const int GuidSize = 16;

    /// <summary>
    /// Constructor.
    /// </summary>
    /// <param name="secretId">ID of the secret</param>
    /// <param name="version">Version number of the value, starting at 1</param>
    public EncryptionContext(Guid secretId, int version)
    {
        if (secretId == Guid.Empty)
            throw new ArgumentException("Secret ID cannot be empty", nameof(secretId));
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);

        SecretId = secretId;
        Version = version;
    }

    /// <summary>
    /// ID of the secret.
    /// </summary>
    public Guid SecretId { get; }

    /// <summary>
    /// Version number of the value.
    /// </summary>
    public int Version { get; }

    /// <summary>
    /// The associated data for AES-GCM. All numbers are big-endian:
    /// length of the purpose (1 byte), purpose (ASCII), format version (1 byte), secret ID (16 bytes),
    /// version number (4 bytes), master key ID (16 bytes).
    /// </summary>
    internal byte[] ToAssociatedData(string purpose, Guid masterKeyId)
    {
        var data = new byte[1 + purpose.Length + 1 + GuidSize + sizeof(int) + GuidSize];
        var rest = data.AsSpan();

        rest[0] = checked((byte)purpose.Length);
        rest = rest[1..];
        rest = rest[Encoding.ASCII.GetBytes(purpose, rest)..];
        rest[0] = FormatVersion;
        rest = rest[1..];
        SecretId.TryWriteBytes(rest, bigEndian: true, out _);
        rest = rest[GuidSize..];
        BinaryPrimitives.WriteInt32BigEndian(rest, Version);
        rest = rest[sizeof(int)..];
        masterKeyId.TryWriteBytes(rest, bigEndian: true, out _);

        return data;
    }
}
