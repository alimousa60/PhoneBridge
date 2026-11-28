package com.phonebridge.domain

import java.io.InputStream

/**
 * P2P file chunking (docs/05-protocol.md §5.2): 16 KiB raw chunks base64-encoded
 * on the wire, sha256 over the raw stream. Pure I/O math — unit-testable without
 * an Android runtime. [FileTransfer] delegates here.
 */
object FileChunker {

    /** Raw bytes per chunk before base64 encoding. */
    const val CHUNK_BYTES = 16 * 1024

    /** Number of chunks a payload of [sizeBytes] occupies (0 for an empty file). */
    fun chunkCount(sizeBytes: Long): Int =
        if (sizeBytes <= 0) 0 else ((sizeBytes + CHUNK_BYTES - 1) / CHUNK_BYTES).toInt()

    /**
     * Reads exactly one chunk into [buf] (or fewer at end of stream).
     * @return bytes read, or -1 at end of stream.
     */
    fun readChunk(stream: InputStream, buf: ByteArray): Int =
        stream.read(buf, 0, minOf(buf.size, CHUNK_BYTES))

    /**
     * Length of the base64 (RFC 4648 WITH padding, no line wrap) encoding of
     * [raw] bytes — the exact size of a chunk's `data` field on the wire.
     */
    fun base64Length(raw: Int): Int {
        require(raw >= 0) { "raw length must be >= 0" }
        return ((raw + 2) / 3) * 4
    }
}
