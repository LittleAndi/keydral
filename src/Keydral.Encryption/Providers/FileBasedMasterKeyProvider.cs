using System.Security.Cryptography;

namespace Keydral.Encryption.Providers;

/// <summary>
/// File-based master key provider for MVP.
/// Reads the master key from a file on disk.
/// </summary>
/// <remarks>
/// ⚠️ Security Note: File-based keys are acceptable for local development but NOT for production.
/// For production, use:
/// - Kubernetes Secret with field encryption at rest
/// - Azure Key Vault
/// - AWS KMS
/// - Hardware Security Module (HSM)
/// - TPM (Trusted Platform Module)
/// </remarks>
public class FileBasedMasterKeyProvider : IMasterKeyProvider
{
    private readonly string _keyFilePath;
    private byte[]? _cachedKey;
    private const int MasterKeySize = 32; // 256-bit key

    public string Algorithm => "AES-256-GCM";
    public int KeySizeInBits => MasterKeySize * 8; // 256 bits

    /// <summary>
    /// Constructor.
    /// </summary>
    /// <param name="keyFilePath">Path to the file containing the base64-encoded master key</param>
    public FileBasedMasterKeyProvider(string keyFilePath)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath))
            throw new ArgumentException("Key file path cannot be empty", nameof(keyFilePath));

        _keyFilePath = keyFilePath;
    }

    /// <summary>
    /// Get the master key from the file.
    /// Reads and caches the key in memory for performance.
    /// </summary>
    public async Task<byte[]> GetMasterKeyAsync(CancellationToken cancellationToken = default)
    {
        // Return cached key if already loaded
        if (_cachedKey != null && _cachedKey.Length == MasterKeySize)
        {
            return _cachedKey;
        }

        // Load key from file
        if (!File.Exists(_keyFilePath))
        {
            throw new InvalidOperationException(
                $"Master key file not found at: {_keyFilePath}. " +
                "To create one, see \"Generate New Master Key\" in docs/SETUP.md.");
        }

        try
        {
            var keyContent = await File.ReadAllTextAsync(_keyFilePath, cancellationToken);
            keyContent = keyContent.Trim();

            // Handle both base64 and raw hex formats
            byte[] keyBytes;
            if (keyContent.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                // Hex format
                keyBytes = Convert.FromHexString(keyContent[2..]);
            }
            else
            {
                // Base64 format
                keyBytes = Convert.FromBase64String(keyContent);
            }

            if (keyBytes.Length != MasterKeySize)
            {
                CryptographicOperations.ZeroMemory(keyBytes);
                throw new InvalidOperationException(
                    $"Master key must be {MasterKeySize} bytes ({KeySizeInBits} bits), but got {keyBytes.Length} bytes");
            }

            // Cache the key
            _cachedKey = keyBytes;
            return keyBytes;
        }
        catch (Exception ex) when (!(ex is InvalidOperationException))
        {
            throw new InvalidOperationException(
                $"Failed to read master key from file: {_keyFilePath}", ex);
        }
    }

    /// <summary>
    /// Verify that the master key file is accessible.
    /// </summary>
    public Task<bool> IsMasterKeyAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return Task.FromResult(File.Exists(_keyFilePath));
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Securely clear the cached key from memory.
    /// </summary>
    public void ClearCache()
    {
        if (_cachedKey != null)
        {
            CryptographicOperations.ZeroMemory(_cachedKey);
            _cachedKey = null;
        }
    }
}
