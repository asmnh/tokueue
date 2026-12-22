using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Tokueue.Data.Postgres;

namespace Tokueue.Api.Status;

internal sealed class KeySecrets(IConfiguration configuration)
{
    private static AesGcm Cipher(string? encoded)
    {
        Span<byte> key = stackalloc byte[32];
        if (encoded is null || !Convert.TryFromBase64String(encoded, key, out var length) || length != key.Length)
            throw new CryptographicException("Missing or invalid API key encryption key.");
        return new AesGcm(key, 16);
    }

    public ApiKey Generate()
    {
        var id = Guid.NewGuid();
        var credential = GenerateCredential(id);
        return new ApiKey
        {
            Id = id, CreatedAt = DateTimeOffset.UtcNow, EncryptedSecret = credential.EncryptedSecret,
            Verifier = credential.Verifier
        };
    }

    public (string Verifier, byte[] EncryptedSecret) GenerateCredential(Guid id)
    {
        using var cipher = Cipher(configuration["ApiKeys:EncryptionKey"]);
        var secret = "tq_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var plaintext = Encoding.ASCII.GetBytes(secret);
        var envelope = new byte[28 + plaintext.Length];
        RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
        cipher.Encrypt(envelope.AsSpan(0, 12), plaintext, envelope.AsSpan(28), envelope.AsSpan(12, 16), id.ToByteArray());
        return (BootstrapCredential.CreateVerifier(secret), envelope);
    }

    public string Reveal(Guid id, byte[] envelope)
    {
        using var cipher = Cipher(configuration["ApiKeys:EncryptionKey"]);
        if (envelope.Length <= 28) throw new CryptographicException();
        var plaintext = new byte[envelope.Length - 28];
        cipher.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28), envelope.AsSpan(12, 16), plaintext, id.ToByteArray());
        return Encoding.ASCII.GetString(plaintext);
    }
}
