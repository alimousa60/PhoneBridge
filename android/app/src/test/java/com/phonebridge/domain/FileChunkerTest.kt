package com.phonebridge.domain

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.security.MessageDigest
import java.util.Base64

/**
 * File chunker (docs/05-protocol.md §5.2): 16 KiB raw chunks, base64 on the
 * wire, sha256 verified in `op:end`.
 */
class FileChunkerTest {

    @Test
    fun `chunk size is 16 kib`() {
        assertEquals(16 * 1024, FileChunker.CHUNK_BYTES)
        assertEquals(16384, FileChunker.CHUNK_BYTES)
    }

    @Test
    fun `chunk count covers the payload with no gaps`() {
        assertEquals(0, FileChunker.chunkCount(0))
        assertEquals(1, FileChunker.chunkCount(1))
        assertEquals(1, FileChunker.chunkCount(16383))
        assertEquals(1, FileChunker.chunkCount(16384))
        assertEquals(2, FileChunker.chunkCount(16385))
        assertEquals(2, FileChunker.chunkCount(32768))
        assertEquals(3, FileChunker.chunkCount(32769))
        assertEquals(10, FileChunker.chunkCount(163840L))
        assertEquals(1000, FileChunker.chunkCount(16384000L))
    }

    @Test
    fun `chunk count never loses the final partial chunk`() {
        for (size in listOf(1L, 100L, 16383L, 16384L, 16385L, 999_999L)) {
            val count = FileChunker.chunkCount(size)
            val covered = count * FileChunker.CHUNK_BYTES
            assertTrue("size=$size", covered >= size)
            assertTrue("size=$size", covered - FileChunker.CHUNK_BYTES < size)
        }
    }

    @Test
    fun `chunk count rejects negative sizes`() {
        assertEquals(0, FileChunker.chunkCount(-1))
        assertEquals(0, FileChunker.chunkCount(Long.MIN_VALUE))
    }

    @Test
    fun `readChunk reads full chunks then the remainder then EOF`() {
        val payload = ByteArray(40_000) { (it % 251).toByte() }
        val stream = ByteArrayInputStream(payload)
        val buf = ByteArray(FileChunker.CHUNK_BYTES)

        val read = ArrayList<ByteArray>()
        while (true) {
            val n = FileChunker.readChunk(stream, buf)
            if (n < 0) break
            read.add(buf.copyOf(n))
        }

        assertEquals(3, read.size) // 16384 + 16384 + 7232
        assertEquals(16384, read[0].size)
        assertEquals(16384, read[1].size)
        assertEquals(40_000 - 2 * 16384, read[2].size)

        val reassembled = read.fold(ByteArray(0)) { acc, chunk -> acc + chunk }
        assertArrayEquals(payload, reassembled)
    }

    @Test
    fun `readChunk returns EOF for an empty stream`() {
        assertEquals(-1, FileChunker.readChunk(ByteArrayInputStream(ByteArray(0)), ByteArray(64)))
    }

    @Test
    fun `readChunk honours a buffer smaller than the chunk size`() {
        val payload = ByteArray(100) { it.toByte() }
        val small = ByteArray(10)
        val stream = ByteArrayInputStream(payload)
        assertEquals(10, FileChunker.readChunk(stream, small))
        assertEquals(10, FileChunker.readChunk(stream, small))
    }

    @Test
    fun `base64 length matches the actual encoded chunk`() {
        for (raw in listOf(0, 1, 2, 3, 4, 100, 16383, 16384)) {
            val data = ByteArray(raw) { (it % 256).toByte() }
            val encoded = Base64.getEncoder().encodeToString(data)
            assertEquals("raw=$raw", encoded.length, FileChunker.base64Length(raw))
        }
    }

    @Test
    fun `base64 length grows monotonically`() {
        var previous = -1
        for (raw in 0..64) {
            val len = FileChunker.base64Length(raw)
            assertTrue(len >= previous)
            previous = len
        }
    }

    @Test
    fun `wire format round trips with sha256 verification`() {
        // Full sender→receiver simulation over the documented wire format.
        val payload = ByteArray(50_000) { ((it * 31) % 256).toByte() }

        // --- sender ---
        val stream = ByteArrayInputStream(payload)
        val buf = ByteArray(FileChunker.CHUNK_BYTES)
        val frames = ArrayList<String>()
        while (true) {
            val n = FileChunker.readChunk(stream, buf)
            if (n < 0) break
            frames.add(Base64.getEncoder().encodeToString(buf.copyOf(n)))
        }
        val sentSha = MessageDigest.getInstance("SHA-256")
            .digest(payload)
            .joinToString("") { "%02x".format(it) }

        // --- receiver ---
        val digest = MessageDigest.getInstance("SHA-256")
        val out = ByteArrayOutputStream()
        for (frame in frames) {
            val chunk = Base64.getDecoder().decode(frame)
            out.write(chunk)
            digest.update(chunk)
        }
        val receivedSha = digest.digest().joinToString("") { "%02x".format(it) }

        assertEquals(sentSha, receivedSha)
        assertArrayEquals(payload, out.toByteArray())
        assertEquals(FileChunker.chunkCount(payload.size.toLong()), frames.size)
    }

    @Test
    fun `every transmitted chunk fits inside the 16 kib budget`() {
        val payload = ByteArray(100_000) { it.toByte() }
        val stream = ByteArrayInputStream(payload)
        val buf = ByteArray(FileChunker.CHUNK_BYTES)
        while (true) {
            val n = FileChunker.readChunk(stream, buf)
            if (n < 0) break
            assertTrue(n in 1..FileChunker.CHUNK_BYTES)
            val encoded = Base64.getEncoder().encodeToString(buf.copyOf(n))
            assertEquals(encoded.length, FileChunker.base64Length(n))
        }
    }
}
