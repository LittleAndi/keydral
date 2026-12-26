namespace Keydral.Storage.Entities;

/// <summary>
/// Represents a master key that has encrypted the data key of at least one secret.
/// Holds identifiers and metadata only. Key material is never stored here: the master key stays with its
/// provider, and each encrypted data key is stored with its secret.
/// </summary>
public class EncryptionKey
{
    /// <summary>
    /// Identifier of the master key, derived from the key itself (see MasterKeyId in Keydral.Encryption).
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Name for organizational use (e.g., "primary-2026-q1"). Is the ID until somebody changes it.
    /// </summary>
    public string KeyId { get; set; } = string.Empty;

    /// <summary>
    /// Encryption algorithm used (e.g., "AES-256-GCM").
    /// </summary>
    public string Algorithm { get; set; } = "AES-256-GCM";

    /// <summary>
    /// Reserved for key rotation. Does not say which key the API uses.
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Timestamp when this key was first used to store a secret.
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Optional timestamp when this key was rotated out.
    /// </summary>
    public DateTime? RotatedAt { get; set; }

    /// <summary>
    /// Navigation property to all secrets encrypted with this key.
    /// </summary>
    public virtual ICollection<Secret> Secrets { get; set; } = new List<Secret>();

    /// <summary>
    /// Navigation property to all secret versions encrypted with this key.
    /// </summary>
    public virtual ICollection<SecretVersion> Versions { get; set; } = new List<SecretVersion>();
}
