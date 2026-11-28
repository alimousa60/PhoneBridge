using System.Security.Cryptography;

namespace SignalServer.Services;

/// <summary>
/// AES-256-GCM encryption for at-rest secrets (proofKeyEnc / totpSecretEnc).
/// Every record gets its own random 12-byte nonce (docs/03 §2, docs/04 §5).
/// </summary>
public sealed class AesGcmProtector
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _key;

    public AesGcmProtector(byte[] masterKey)
    {
        if (masterKey.Length != 32)
        {
            throw new ArgumentException("AES-256-GCM requires a 32-byte key.");
        }
        _key = (byte[])masterKey.Clone();
    }

    public (byte[] Ciphertext, byte[] Nonce) Encrypt(byte[] plaintext)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagSize];
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);

        // Store tag appended to the ciphertext so each record is a single blob.
        byte[] result = new byte[ciphertext.Length + tag.Length];
        Buffer.BlockCopy(ciphertext, 0, result, 0, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, result, ciphertext.Length, tag.Length);
        return (result, nonce);
    }

    public byte[] Decrypt(byte[] ciphertextWithTag, byte[] nonce)
    {
        if (nonce.Length != NonceSize)
        {
            throw new CryptographicException("Invalid nonce length.");
        }
        if (ciphertextWithTag.Length < TagSize)
        {
            throw new CryptographicException("Ciphertext too short.");
        }
        int ctLen = ciphertextWithTag.Length - TagSize;
        byte[] ciphertext = new byte[ctLen];
        byte[] tag = new byte[TagSize];
        Buffer.BlockCopy(ciphertextWithTag, 0, ciphertext, 0, ctLen);
        Buffer.BlockCopy(ciphertextWithTag, ctLen, tag, 0, TagSize);

        byte[] plaintext = new byte[ctLen];
        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }

    /// <summary>Encrypts a UTF-8 string; returns (blob, nonce).</summary>
    public (byte[] Blob, byte[] Nonce) EncryptString(string value) =>
        Encrypt(System.Text.Encoding.UTF8.GetBytes(value));

    /// <summary>Decrypts a blob produced by <see cref="EncryptString"/>.</summary>
    public string DecryptString(byte[] blob, byte[] nonce) =>
        System.Text.Encoding.UTF8.GetString(Decrypt(blob, nonce));
}
