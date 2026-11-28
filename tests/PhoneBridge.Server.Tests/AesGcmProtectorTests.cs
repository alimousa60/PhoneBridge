using System.Security.Cryptography;
using SignalServer.Services;
using Xunit;

namespace PhoneBridge.Server.Tests;

public class AesGcmProtectorTests
{
    private static readonly byte[] Key =
        Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void RoundTrip_Bytes()
    {
        var protector = new AesGcmProtector(Key);
        byte[] plaintext = "super secret proof key"u8.ToArray();

        var (ciphertext, nonce) = protector.Encrypt(plaintext);
        byte[] recovered = protector.Decrypt(ciphertext, nonce);

        Assert.Equal(plaintext, recovered);
    }

    [Fact]
    public void RoundTrip_String()
    {
        var protector = new AesGcmProtector(Key);
        var (blob, nonce) = protector.EncryptString("TOTP-secret-base32");
        Assert.Equal("TOTP-secret-base32", protector.DecryptString(blob, nonce));
    }

    [Fact]
    public void Nonce_IsUniquePerRecord()
    {
        var protector = new AesGcmProtector(Key);
        byte[] plaintext = "same input"u8.ToArray();

        var (firstCt, firstNonce) = protector.Encrypt(plaintext);
        var (secondCt, secondNonce) = protector.Encrypt(plaintext);

        Assert.NotEqual(firstNonce, secondNonce);
        Assert.NotEqual(firstCt, secondCt); // fresh nonce ⇒ fresh ciphertext+tag
    }

    [Fact]
    public void TamperedCiphertext_Throws()
    {
        var protector = new AesGcmProtector(Key);
        var (ciphertext, nonce) = protector.Encrypt("payload"u8.ToArray());
        ciphertext[0] ^= 0xFF;

        // ThrowsAny: the runtime throws AuthenticationTagMismatchException, which
        // derives from CryptographicException — any of them proves the tag is checked.
        Assert.ThrowsAny<CryptographicException>(() => protector.Decrypt(ciphertext, nonce));
    }

    [Fact]
    public void WrongKey_Throws()
    {
        var protector = new AesGcmProtector(Key);
        var other = new AesGcmProtector(Enumerable.Repeat((byte)0x42, 32).ToArray());
        var (ciphertext, nonce) = protector.Encrypt("payload"u8.ToArray());

        Assert.ThrowsAny<CryptographicException>(() => other.Decrypt(ciphertext, nonce));
    }

    [Fact]
    public void WrongNonce_Throws()
    {
        var protector = new AesGcmProtector(Key);
        var (ciphertext, _) = protector.Encrypt("payload"u8.ToArray());

        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Decrypt(ciphertext, new byte[12]));
    }

    [Fact]
    public void RejectsNon32ByteKey()
    {
        Assert.Throws<ArgumentException>(() => new AesGcmProtector(new byte[16]));
    }
}
