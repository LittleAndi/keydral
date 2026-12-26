using System.Text;
using Keydral.Encryption.Models;
using Keydral.Encryption.Configuration;
using Keydral.Encryption.Extensions;
using Keydral.Encryption.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Keydral.Encryption.Tests;

/// <summary>
/// Tests for envelope encryption service.
/// </summary>
public class EnvelopeEncryptionTests
{
    private static readonly EncryptionContext Context = new(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), "Team/nyckel-åäö", 7);

    private readonly IMasterKeyProvider _masterKeyProvider;
    private readonly IEncryptionService _encryptionService;

    public EnvelopeEncryptionTests()
    {
        // Create a test master key provider with a fixed key
        _masterKeyProvider = new TestMasterKeyProvider();
        _encryptionService = new EnvelopeEncryptionService(_masterKeyProvider, new EncryptionOptions());
    }

    [Fact]
    public async Task Encrypt_ShouldEncryptSecretValue()
    {
        // Arrange
        var plaintext = "my-secret-password-123";

        // Act
        var encrypted = await _encryptionService.EncryptAsync(plaintext, Context);

        // Assert
        Assert.NotNull(encrypted);
        Assert.NotEmpty(encrypted.EncryptedData);
        Assert.NotEqual(plaintext, encrypted.EncryptedData);
    }

    [Fact]
    public async Task Decrypt_ShouldDecryptEncryptedSecret()
    {
        // Arrange
        var plaintext = "my-secret-password-123";
        var encrypted = await _encryptionService.EncryptAsync(plaintext, Context);

        // Act
        var decrypted = await _encryptionService.DecryptAsync(encrypted, Context);

        // Assert
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public async Task EncryptDecrypt_RoundTrip_WithMultipleSecrets()
    {
        // Arrange
        var secrets = new[]
        {
            "password123",
            "api-key-with-special-chars-!@#$%",
            "🔐 emoji password 🔑",
            "s",  // Single character
            "very long secret " + new string('x', 1000),
            string.Concat(Enumerable.Repeat("långt värde 秘密 🔐\n", 50_000))
        };

        // Act & Assert
        foreach (var secret in secrets)
        {
            var encrypted = await _encryptionService.EncryptAsync(secret, Context);
            var decrypted = await _encryptionService.DecryptAsync(encrypted, Context);
            Assert.Equal(secret, decrypted);
        }
    }

    [Fact]
    public async Task DifferentCalls_ShouldProduceDifferentCiphertexts()
    {
        // Arrange
        var plaintext = "same-secret";

        // Act
        var encrypted1 = await _encryptionService.EncryptAsync(plaintext, Context);
        var key1 = encrypted1.EncryptedDataKey;
        var iv1 = encrypted1.KeyInitializationVector;
        var tag1 = encrypted1.KeyAuthenticationTag;

        var encrypted2 = await _encryptionService.EncryptAsync(plaintext, Context);
        var key2 = encrypted2.EncryptedDataKey;
        var iv2 = encrypted2.KeyInitializationVector;
        var tag2 = encrypted2.KeyAuthenticationTag;

        // Assert different ciphertexts
        Assert.NotEqual(encrypted1.EncryptedData, encrypted2.EncryptedData);

        // Assert different DEKs (each call generates a new DEK)
        Assert.NotEqual(key1, key2);
        Assert.NotEqual(iv1, iv2);
        Assert.NotEqual(tag1, tag2);

        // But both should decrypt to the same plaintext
        var decrypted1 = await _encryptionService.DecryptAsync(encrypted1, Context);
        Assert.Equal(plaintext, decrypted1);

        var decrypted2 = await _encryptionService.DecryptAsync(encrypted2, Context);
        Assert.Equal(plaintext, decrypted2);
    }

    [Fact]
    public async Task EncryptAsyncWithNullOrEmptySecret_ShouldThrow()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(() => _encryptionService.EncryptAsync(null!, Context));
        await Assert.ThrowsAsync<ArgumentException>(() => _encryptionService.EncryptAsync("", Context));
    }

    [Fact]
    public async Task DecryptAsyncWithNullSecret_ShouldThrow()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => _encryptionService.DecryptAsync(null!, Context));
    }

    [Fact]
    public async Task MissingContext_ShouldThrow()
    {
        var encrypted = await _encryptionService.EncryptAsync("value", Context);

        await Assert.ThrowsAsync<ArgumentNullException>(() => _encryptionService.EncryptAsync("value", null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _encryptionService.DecryptAsync(encrypted, null!));
        Assert.Throws<ArgumentException>(() => new EncryptionContext(Guid.Empty, "name", 1));
        Assert.Throws<ArgumentNullException>(() => new EncryptionContext(Guid.NewGuid(), null!, 1));
        Assert.Throws<ArgumentException>(() => new EncryptionContext(Guid.NewGuid(), "", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EncryptionContext(Guid.NewGuid(), "name", 0));

        // Half of a surrogate pair is not valid Unicode.
        Assert.ThrowsAny<ArgumentException>(() => new EncryptionContext(Guid.NewGuid(), "🔐"[..1], 1));
    }

    [Fact]
    public void AssociatedData_IsUnambiguous()
    {
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var keyId = Guid.Parse("a0a1a2a3-a4a5-a6a7-a8a9-aaabacadaeaf");

        var data = new EncryptionContext(id, "Aå", 7).ToAssociatedData("xy", keyId);
        byte[][] others =
        [
            // The first bytes of a field moved to the end of the field before it, or the other way around.
            new EncryptionContext(id, "Aå", 7).ToAssociatedData("x", keyId),
            new EncryptionContext(id, "yAå", 7).ToAssociatedData("x", keyId),
            new EncryptionContext(id, "å", 7).ToAssociatedData("xyA", keyId),
            new EncryptionContext(id, "å", 7).ToAssociatedData("xy", keyId),
            new EncryptionContext(id, "Aå", 7 << 8).ToAssociatedData("xy", keyId),
            new EncryptionContext(keyId, "Aå", 7).ToAssociatedData("xy", id)
        ];

        Assert.Equal(
            "02" + "7879" + "01" + "00112233445566778899AABBCCDDEEFF" + "00000007"
            + "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF" + "00000003" + "41C3A5",
            Convert.ToHexString(data));
        Assert.Equal(others.Length + 1, others.Append(data).Select(Convert.ToHexString).Distinct().Count());
    }

    [Fact]
    public async Task Decrypt_ForAnotherName_Fails()
    {
        var name = "Café-" + new string('n', 100_000);
        var encrypted = await _encryptionService.EncryptAsync("value", WithName(name));

        Assert.Equal("value", await _encryptionService.DecryptAsync(encrypted, WithName(name)));
        foreach (var other in new[]
        {
            name.ToLowerInvariant(), name.Normalize(NormalizationForm.FormD), name + "n", name[..^1], name + " ", "other"
        })
        {
            await AssertCannotDecryptAsync(encrypted, WithName(other));
        }

        static EncryptionContext WithName(string name) => new(Context.SecretId, name, Context.Version);
    }

    /// <summary>
    /// The value was encrypted by another implementation. Stored values can no longer be read if this fails.
    /// </summary>
    [Fact]
    public async Task Decrypt_ReadsTheStoredFormat()
    {
        var stored = new EncryptedSecret(
            encryptedData: "C2dN3kgsnf+IOscruWKOICji",
            encryptedDataKey: "V+LHFkygTkH8fU0zNEp89/tfveiltiDry+I916E0wA4=",
            initializationVector: "AgICAgICAgICAgIC",
            authenticationTag: "eWvtEWbSBXDE1/iW4vCIqg==",
            keyInitializationVector: "AQEBAQEBAQEBAQEB",
            keyAuthenticationTag: "PLi1tdTH2aO8btbzEWFw4g==",
            encryptionKeyId: Guid.Parse("ca2a2584-c964-163e-d49c-f2a58d210dd3"));

        Assert.Equal("fixed value åäö", await _encryptionService.DecryptAsync(stored, Context));
    }

    [Fact]
    public async Task Decrypt_ForAnotherSecretOrVersion_Fails()
    {
        var encrypted = await _encryptionService.EncryptAsync("value", Context);

        await AssertCannotDecryptAsync(encrypted, new EncryptionContext(Guid.NewGuid(), Context.Name, Context.Version));
        await AssertCannotDecryptAsync(encrypted, new EncryptionContext(Context.SecretId, Context.Name, Context.Version + 1));
        await AssertCannotDecryptAsync(encrypted, new EncryptionContext(Context.SecretId, Context.Name, Context.Version - 1));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Decrypt_WithFieldsOfAnotherSecret_Fails(bool value, bool dataKey)
    {
        var own = await _encryptionService.EncryptAsync("value", Context);
        var other = await _encryptionService.EncryptAsync("value", new EncryptionContext(Guid.NewGuid(), Context.Name, Context.Version));

        var mixed = Combine(value ? other : own, dataKey ? other : own);

        await AssertCannotDecryptAsync(mixed, Context);
        Assert.Equal("value", await _encryptionService.DecryptAsync(Combine(own, own), Context));
    }

    [Fact]
    public async Task Decrypt_WithTheValueAsDataKey_Fails()
    {
        // 32 characters, as long as a data key.
        var own = await _encryptionService.EncryptAsync(new string('k', 32), Context);
        var swapped = new EncryptedSecret(
            own.EncryptedDataKey, own.EncryptedData, own.KeyInitializationVector, own.KeyAuthenticationTag,
            own.InitializationVector, own.AuthenticationTag, own.EncryptionKeyId);

        await AssertCannotDecryptAsync(swapped, Context);
    }

    [Theory]
    [InlineData("")]
    [InlineData("AAAA")]
    [InlineData("not base64")]
    public async Task Decrypt_DamagedFields_Fails(string damaged)
    {
        var encrypted = await _encryptionService.EncryptAsync("value", Context);
        var changes = new Action<EncryptedSecret>[]
        {
            secret => secret.EncryptedData = damaged,
            secret => secret.EncryptedDataKey = damaged,
            secret => secret.InitializationVector = damaged,
            secret => secret.AuthenticationTag = damaged,
            secret => secret.KeyInitializationVector = damaged,
            secret => secret.KeyAuthenticationTag = damaged
        };

        foreach (var change in changes)
        {
            var copy = Combine(encrypted, encrypted);
            change(copy);
            await AssertCannotDecryptAsync(copy, Context);
        }
    }

    [Fact]
    public async Task Decrypt_WithAnotherMasterKey_NamesBothKeys()
    {
        var otherKey = Enumerable.Repeat((byte)0x42, 32).ToArray();
        var encrypted = await _encryptionService.EncryptAsync("value", Context);
        var service = new EnvelopeEncryptionService(new TestMasterKeyProvider(otherKey), new EncryptionOptions());

        var exception = await Assert.ThrowsAsync<SecretDecryptionException>(() => service.DecryptAsync(encrypted, Context));
        Assert.Contains(encrypted.EncryptionKeyId.ToString(), exception.Message);
        Assert.Contains(MasterKeyId.Derive(otherKey).ToString(), exception.Message);

        // Claiming that the value was encrypted with the other key does not help either.
        encrypted.EncryptionKeyId = MasterKeyId.Derive(otherKey);
        await Assert.ThrowsAsync<SecretDecryptionException>(() => service.DecryptAsync(encrypted, Context));
    }

    [Fact]
    public async Task MasterKeyId_DependsOnTheKeyOnly()
    {
        var key = await _masterKeyProvider.GetMasterKeyAsync();
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, Convert.ToBase64String(key));
            var file = new FileBasedMasterKeyProvider(path);
            var first = MasterKeyId.Derive(await file.GetMasterKeyAsync());
            var kubernetes = MasterKeyId.Derive(await new KubernetesSecretMasterKeyProvider(path).GetMasterKeyAsync());
            await File.WriteAllTextAsync(path, "0x" + Convert.ToHexString(key));
            var hex = MasterKeyId.Derive(await new FileBasedMasterKeyProvider(path).GetMasterKeyAsync());
            key = [.. key];
            key[31] ^= 1;
            await File.WriteAllTextAsync(path, Convert.ToBase64String(key));
            var replaced = MasterKeyId.Derive(await new FileBasedMasterKeyProvider(path).GetMasterKeyAsync());

            Assert.Equal(Guid.Parse("ca2a2584-c964-163e-d49c-f2a58d210dd3"), first);
            Assert.Equal((first, first), (kubernetes, hex));
            Assert.NotEqual(first, replaced);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MissingMasterKeyFile_PointsToTheDocumentation()
    {
        var provider = new FileBasedMasterKeyProvider(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetMasterKeyAsync());

        Assert.Contains("docs/SETUP.md", exception.Message);
    }

    [Fact]
    public async Task ClearCache_WipesTheMasterKey()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, Convert.ToBase64String(await _masterKeyProvider.GetMasterKeyAsync()));
            var file = new FileBasedMasterKeyProvider(path);
            var kubernetes = new KubernetesSecretMasterKeyProvider(path);
            var keys = new[] { await file.GetMasterKeyAsync(), await kubernetes.GetMasterKeyAsync() };

            file.ClearCache();
            kubernetes.ClearCache();

            Assert.All(keys, key => Assert.All(key, value => Assert.Equal(0, value)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private async Task AssertCannotDecryptAsync(EncryptedSecret encrypted, EncryptionContext context)
    {
        var exception = await Assert.ThrowsAsync<SecretDecryptionException>(
            () => _encryptionService.DecryptAsync(encrypted, context));
        Assert.Contains(context.SecretId.ToString(), exception.Message);
    }

    private static EncryptedSecret Combine(EncryptedSecret value, EncryptedSecret dataKey) => new(
        value.EncryptedData, dataKey.EncryptedDataKey, value.InitializationVector, value.AuthenticationTag,
        dataKey.KeyInitializationVector, dataKey.KeyAuthenticationTag, dataKey.EncryptionKeyId);

    [Fact]
    public void Constructor_WithUnsupportedAlgorithm_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var options = new EncryptionOptions { Algorithm = "AES-128-GCM" };

        // Act & Assert
        var ex = Assert.Throws<InvalidOperationException>(
            () => new EnvelopeEncryptionService(_masterKeyProvider, options));
        Assert.Contains("AES-128-GCM", ex.Message);
        Assert.Contains("AES-256-GCM", ex.Message);
    }

    [Fact]
    public void AddEncryption_WithUnsupportedAlgorithm_ShouldThrowAtRegistration()
    {
        // Arrange - build an IConfiguration with an unsupported algorithm
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Encryption:Algorithm"] = "AES-128-GCM",
                ["Encryption:Provider"] = "none",
            })
            .Build();
        var services = new ServiceCollection();

        // Act & Assert - must throw during AddEncryption, not during first resolution
        var ex = Assert.Throws<InvalidOperationException>(
            () => services.AddEncryption(config));
        Assert.Contains("AES-128-GCM", ex.Message);
        Assert.Contains("AES-256-GCM", ex.Message);
    }

    [Fact]
    public async Task EncryptDecrypt_WithSecureWipeDisabled_ShouldRoundTrip()
    {
        // Arrange
        var options = new EncryptionOptions { SecureWipeEnabled = false };
        var service = new EnvelopeEncryptionService(_masterKeyProvider, options);
        var plaintext = "secret-no-secure-wipe";

        // Act
        var encrypted = await service.EncryptAsync(plaintext, Context);
        var decrypted = await service.DecryptAsync(encrypted, Context);

        // Assert
        Assert.Equal(plaintext, decrypted);
    }
}

/// <summary>
/// Test implementation of master key provider.
/// Uses a fixed key for deterministic testing.
/// </summary>
public class TestMasterKeyProvider : IMasterKeyProvider
{
    private readonly byte[] _masterKey;

    public string Algorithm => "AES-256-GCM";
    public int KeySizeInBits => 256;

    public TestMasterKeyProvider(byte[] masterKey)
    {
        _masterKey = masterKey;
    }

    public TestMasterKeyProvider()
    {
        // Fixed test key (256 bits / 32 bytes) - DO NOT USE IN PRODUCTION
        _masterKey = new byte[]
        {
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
            0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F,
            0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17,
            0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F
        };
    }

    public Task<byte[]> GetMasterKeyAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_masterKey);
    }

    public Task<bool> IsMasterKeyAvailableAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(true);
    }
}
