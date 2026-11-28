using System.Security.Cryptography;

namespace PhoneBridge.Core.UseCases;

/// <summary>
/// Splits a file into DataChannel chunks of at most 16 KiB raw bytes
/// (docs/05-protocol.md §5.2: "file.chunk ≤ 16KB بعد base64" — a 16 KiB raw
/// chunk base64-encodes to ~21.3K chars, so we cap raw at 12 KiB to keep the
/// base64 payload ≤ 16 KB after encoding... see <see cref="RawChunkSize"/> note).
/// Pure logic — unit tested for boundaries and SHA-256.
/// </summary>
public static class FileChunker
{
    /// <summary>
    /// Raw bytes per chunk. The protocol caps the *base64* data field at 16 KB
    /// (16 * 1024 chars), so raw = 12 * 1024 → base64 = 16384 chars exactly.
    /// </summary>
    public const int RawChunkSize = 12 * 1024;

    /// <summary>Maximum base64 payload length for one file.chunk message.</summary>
    public const int MaxBase64Length = 16 * 1024;

    /// <summary>Yields (seq, bytes) chunks for the stream.</summary>
    public static IEnumerable<(int Seq, byte[] Data)> Chunk(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = new byte[RawChunkSize];
        int seq = 0;
        int read;
        while ((read = ReadExactly(stream, buffer)) > 0)
        {
            // Always copy: the reusable buffer is overwritten by the next read,
            // so consumers that collect chunks must never see shared arrays.
            byte[] chunk = buffer.AsSpan(0, read).ToArray();
            yield return (seq++, chunk);
            if (read < buffer.Length) break;
        }
    }

    public static IEnumerable<(int Seq, byte[] Data)> Chunk(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        foreach (var c in Chunk(ms)) yield return c;
    }

    /// <summary>SHA-256 of the whole file as lowercase hex.</summary>
    public static string Sha256Hex(Stream stream)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static int ReadExactly(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
