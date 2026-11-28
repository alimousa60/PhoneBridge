using System.Security.Cryptography;
using System.Text;
using PhoneBridge.Core.UseCases;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

/// <summary>
/// FileChunker — docs/05-protocol.md §5.2: raw chunks cap at 12 KiB so the
/// base64 data field stays ≤ 16 KB, chunks are ordered, SHA-256 hex verified.
/// </summary>
public class FileChunkerTests
{
    [Fact]
    public void Chunk_EmptyStream_YieldsNothing()
    {
        using var ms = new MemoryStream();
        Assert.Empty(FileChunker.Chunk(ms));
    }

    [Fact]
    public void Chunk_ExactSingleChunk_IsOnePiece()
    {
        byte[] data = new byte[FileChunker.RawChunkSize];
        var chunks = FileChunker.Chunk(data).ToList();

        Assert.Single(chunks);
        Assert.Equal(0, chunks[0].Seq);
        Assert.Equal(FileChunker.RawChunkSize, chunks[0].Data.Length);
    }

    [Fact]
    public void Chunk_OneByteOver_YieldsTwoChunks()
    {
        byte[] data = new byte[FileChunker.RawChunkSize + 1];
        var chunks = FileChunker.Chunk(data).ToList();

        Assert.Equal(2, chunks.Count);
        Assert.Equal(0, chunks[0].Seq);
        Assert.Equal(1, chunks[1].Seq);
        Assert.Equal(FileChunker.RawChunkSize, chunks[0].Data.Length);
        Assert.Equal(1, chunks[1].Data.Length);
    }

    [Fact]
    public void Chunk_ExactlyTwoChunks_NoTrailingEmptyPiece()
    {
        byte[] data = new byte[FileChunker.RawChunkSize * 2];
        var chunks = FileChunker.Chunk(data).ToList();

        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, c => Assert.Equal(FileChunker.RawChunkSize, c.Data.Length));
    }

    [Fact]
    public void Chunk_SeqIsContiguousAndBase64StaysUnder16Kb()
    {
        byte[] data = new byte[FileChunker.RawChunkSize * 3 + 7];
        RandomNumberGenerator.Fill(data);
        var chunks = FileChunker.Chunk(data).ToList();

        Assert.Equal(4, chunks.Count);
        for (int i = 0; i < chunks.Count; i++)
        {
            Assert.Equal(i, chunks[i].Seq);
            string b64 = Convert.ToBase64String(chunks[i].Data);
            Assert.True(b64.Length <= FileChunker.MaxBase64Length,
                $"chunk {i} base64 length {b64.Length} exceeds the 16 KB cap");
        }

        // The pieces reassemble to the original bytes.
        using var reassembled = new MemoryStream();
        foreach (var (_, piece) in chunks) reassembled.Write(piece);
        Assert.Equal(data, reassembled.ToArray());
    }

    [Fact]
    public void Chunk_NonAlignedSize_LastPieceHoldsRemainder()
    {
        byte[] data = new byte[FileChunker.RawChunkSize + 123];
        var chunks = FileChunker.Chunk(data).ToList();

        Assert.Equal(2, chunks.Count);
        Assert.Equal(123, chunks[1].Data.Length);
    }

    [Fact]
    public void Sha256Hex_KnownVector_Matches()
    {
        // FIPS 180-2 test vector: SHA256("abc").
        byte[] abc = Encoding.ASCII.GetBytes("abc");
        using var ms = new MemoryStream(abc);

        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            FileChunker.Sha256Hex(ms));
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            FileChunker.Sha256Hex(abc));
    }

    [Fact]
    public void Sha256Hex_IsCaseInsensitiveHexOfStreamingHash()
    {
        byte[] data = new byte[FileChunker.RawChunkSize * 2 + 5];
        RandomNumberGenerator.Fill(data);
        using var ms = new MemoryStream(data);

        string expected = Convert.ToHexString(
            SHA256.HashData(data)).ToLowerInvariant();

        Assert.Equal(expected, FileChunker.Sha256Hex(ms));
        Assert.Equal(expected, FileChunker.Sha256Hex(data));
    }
}
