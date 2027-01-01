using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PaymentsLedger.Infrastructure.Gateways;

namespace PaymentsLedger.Infrastructure.Webhooks;

/// <summary>
/// Encrypts webhook secrets with AES-256-GCM. They cannot be hashed like passwords, because signing needs the
/// original value.
/// </summary>
public sealed class SecretProtector
{
    public const string KeySetting = "Webhooks:EncryptionKey";

    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] _key;

    /// <param name="base64Key">32 random bytes in base64.</param>
    public SecretProtector(string base64Key)
    {
        var key = new byte[KeySize];

        _key = Convert.TryFromBase64String(base64Key, key, out var length) && length == KeySize
            ? key
            : throw new InvalidOperationException($"Setting '{KeySetting}' must be {KeySize} bytes in base64.");
    }

    /// <param name="endpointId">The result can only be decrypted for the same endpoint.</param>
    /// <returns>Nonce, tag and encrypted text.</returns>
    public byte[] Encrypt(string secret, Guid endpointId)
    {
        var text = Encoding.UTF8.GetBytes(secret);
        var result = new byte[NonceSize + TagSize + text.Length];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(
            nonce, text, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize),
            endpointId.ToByteArray());

        return result;
    }

    public string Decrypt(ReadOnlySpan<byte> encrypted, Guid endpointId)
    {
        var text = new byte[encrypted.Length - NonceSize - TagSize];

        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(
            encrypted[..NonceSize], encrypted[(NonceSize + TagSize)..], encrypted.Slice(NonceSize, TagSize), text,
            endpointId.ToByteArray());

        return Encoding.UTF8.GetString(text);
    }
}

public static class SecretProtectorSetup
{
    public static IServiceCollection AddSecretProtector(this IServiceCollection services, IConfiguration configuration) =>
        services.AddSingleton(_ => new SecretProtector(configuration.GetRequiredSetting(SecretProtector.KeySetting)));
}
