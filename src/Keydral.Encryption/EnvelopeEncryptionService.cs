using System.Security.Cryptography;
using System.Text;
using Keydral.Encryption.Configuration;
using Keydral.Encryption.Models;
using Keydral.Encryption.Providers;
using Keydral.Encryption.Utilities;

namespace Keydral.Encryption;

/// <summary>
/// Encryption service implementing envelope encryption.
/// - Master key encrypts data encryption keys (DEKs)
/// - DEKs encrypt actual secret values
/// Both are tied to the version of the secret that the value belongs to.
/// </summary>
public interface IEncryptionService
{
    /// <summary>
    /// Encrypt a secret value using envelope encryption.
    /// </summary>
    /// <param name="secretValue">The value</param>
    /// <param name="context">The version of the secret that the value will be stored as</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task<EncryptedSecret> EncryptAsync(
        string secretValue,
        EncryptionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Decrypt an encrypted secret.
    /// </summary>
    /// <param name="encryptedSecret">The stored value</param>
    /// <param name="context">The version of the secret that the value is stored as</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="SecretDecryptionException">
    /// The value was encrypted with another master key or for another secret or version, or is damaged.
    /// </exception>
    Task<string> DecryptAsync(
        EncryptedSecret encryptedSecret,
        EncryptionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of envelope encryption using AES-256-GCM.
/// </summary>
public class EnvelopeEncryptionService : IEncryptionService
{
    private readonly IMasterKeyProvider _masterKeyProvider;
    private readonly bool _secureWipeEnabled;
    private const string SupportedAlgorithm = "AES-256-GCM";
    private const string ValuePurpose = "keydral/secret-value";
    private const string DataKeyPurpose = "keydral/data-key";
    private const int KeySizeInBytes = 32; // 256 bits
    private const int IVSizeInBytes = 12; // 96 bits (standard for GCM)
    private const int TagSizeInBytes = 16; // 128 bits (GCM tag)

    /// <summary>
    /// Constructor.
    /// </summary>
    public EnvelopeEncryptionService(IMasterKeyProvider masterKeyProvider, EncryptionOptions options)
    {
        _masterKeyProvider = masterKeyProvider ?? throw new ArgumentNullException(nameof(masterKeyProvider));

        if (options == null)
            throw new ArgumentNullException(nameof(options));

        if (options.Algorithm != SupportedAlgorithm)
            throw new InvalidOperationException(
                $"Unsupported algorithm: '{options.Algorithm}'. " +
                $"The only supported algorithm is '{SupportedAlgorithm}'. " +
                $"Set Encryption:Algorithm to '{SupportedAlgorithm}' or remove it to use the default.");

        _secureWipeEnabled = options.SecureWipeEnabled;
    }

    /// <summary>
    /// Encrypt a secret value using envelope encryption.
    /// 1. Generate a random data encryption key (DEK)
    /// 2. Encrypt the DEK with the master key
    /// 3. Encrypt the secret with the DEK
    /// 4. Return encrypted secret + encrypted DEK + IVs + auth tags + master key ID
    /// </summary>
    public async Task<EncryptedSecret> EncryptAsync(
        string secretValue,
        EncryptionContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(secretValue))
            throw new ArgumentException("Secret value cannot be empty", nameof(secretValue));
        ArgumentNullException.ThrowIfNull(context);

        // The provider may cache the master key, so it must not be wiped here.
        var masterKey = await _masterKeyProvider.GetMasterKeyAsync(cancellationToken);
        var masterKeyId = MasterKeyId.Derive(masterKey);

        var dek = new byte[KeySizeInBytes];
        byte[]? valueBytes = null;
        try
        {
            RandomNumberGenerator.Fill(dek);
            valueBytes = Encoding.UTF8.GetBytes(secretValue);

            var (encryptedDek, keyIv, keyTag) = Encrypt(dek, masterKey, context.ToAssociatedData(DataKeyPurpose, masterKeyId));
            var (encryptedData, dataIv, dataTag) = Encrypt(valueBytes, dek, context.ToAssociatedData(ValuePurpose, masterKeyId));

            return new EncryptedSecret(
                encryptedData: Convert.ToBase64String(encryptedData),
                encryptedDataKey: Convert.ToBase64String(encryptedDek),
                initializationVector: Convert.ToBase64String(dataIv),
                authenticationTag: Convert.ToBase64String(dataTag),
                keyInitializationVector: Convert.ToBase64String(keyIv),
                keyAuthenticationTag: Convert.ToBase64String(keyTag),
                encryptionKeyId: masterKeyId);
        }
        finally
        {
            Wipe(dek);
            Wipe(valueBytes);
        }
    }

    /// <summary>
    /// Decrypt an encrypted secret.
    /// 1. Decrypt the DEK using the master key
    /// 2. Decrypt the secret using the DEK
    /// </summary>
    public async Task<string> DecryptAsync(
        EncryptedSecret encryptedSecret,
        EncryptionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(encryptedSecret);
        ArgumentNullException.ThrowIfNull(context);

        // The provider may cache the master key, so it must not be wiped here.
        var masterKey = await _masterKeyProvider.GetMasterKeyAsync(cancellationToken);
        var masterKeyId = MasterKeyId.Derive(masterKey);
        if (encryptedSecret.EncryptionKeyId != masterKeyId)
            throw new SecretDecryptionException(
                $"The value was encrypted with master key {encryptedSecret.EncryptionKeyId}, " +
                $"but the loaded master key is {masterKeyId}");

        byte[]? dek = null;
        byte[]? valueBytes = null;
        try
        {
            dek = Decrypt(
                encryptedSecret.EncryptedDataKey,
                encryptedSecret.KeyInitializationVector,
                encryptedSecret.KeyAuthenticationTag,
                masterKey,
                context.ToAssociatedData(DataKeyPurpose, masterKeyId));
            valueBytes = Decrypt(
                encryptedSecret.EncryptedData,
                encryptedSecret.InitializationVector,
                encryptedSecret.AuthenticationTag,
                dek,
                context.ToAssociatedData(ValuePurpose, masterKeyId));

            return Encoding.UTF8.GetString(valueBytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            // Wrong base64, wrong lengths and failed authentication all mean the same: this is not the value
            // that was stored for this version of the secret.
            throw new SecretDecryptionException(
                $"The stored value is damaged, or does not belong to version {context.Version} of secret {context.SecretId} with its current name", ex);
        }
        finally
        {
            Wipe(dek);
            Wipe(valueBytes);
        }
    }

    /// <summary>
    /// Wipe keys and values from memory using the configured wipe strategy.
    /// </summary>
    private void Wipe(byte[]? bytes)
    {
        if (bytes == null)
            return;

        if (_secureWipeEnabled)
            SecureMemory.SecureWipeBytes(bytes);
        else
            SecureMemory.ZeroBytes(bytes);
    }

    /// <summary>
    /// Encrypt data with AES-256-GCM and a random IV.
    /// </summary>
    private static (byte[] ciphertext, byte[] iv, byte[] authTag) Encrypt(byte[] plaintext, byte[] key, byte[] associatedData)
    {
        using var cipher = new AesGcm(key, TagSizeInBytes);
        var iv = RandomNumberGenerator.GetBytes(IVSizeInBytes);
        var ciphertext = new byte[plaintext.Length];
        var authTag = new byte[TagSizeInBytes];

        cipher.Encrypt(iv, plaintext, ciphertext, authTag, associatedData);

        return (ciphertext, iv, authTag);
    }

    /// <summary>
    /// Decrypt base64-encoded data with AES-256-GCM. The caller must wipe the result.
    /// </summary>
    private static byte[] Decrypt(string ciphertext, string iv, string authTag, byte[] key, byte[] associatedData)
    {
        using var cipher = new AesGcm(key, TagSizeInBytes);
        var ciphertextBytes = Convert.FromBase64String(ciphertext);
        var plaintext = new byte[ciphertextBytes.Length];

        // Clears the plaintext if the authentication fails.
        cipher.Decrypt(Convert.FromBase64String(iv), ciphertextBytes, Convert.FromBase64String(authTag), plaintext, associatedData);

        return plaintext;
    }
}
