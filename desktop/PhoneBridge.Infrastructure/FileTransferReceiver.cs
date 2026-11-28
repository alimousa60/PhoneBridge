using System.Text.Json;
using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// Assembles an incoming phone→PC file transfer (docs/05 §5.2, dir="to_pc"):
/// file.start opens a sink, file.chunk payloads are base64-decoded and written
/// in seq order (the control channel is ordered+reliable), file.end verifies the
/// sender's SHA-256 hex. Any inconsistency aborts the partial file and reports
/// op:"error" back over the control channel.
/// </summary>
public sealed class FileTransferReceiver
{
    private readonly IFileSink _sink;
    private readonly Func<string, string, Task> _sendError;
    private readonly Dictionary<string, Pending> _open = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <param name="sendError">(fileId, reason) → sends {t:"file",op:"error"} to the phone.</param>
    public FileTransferReceiver(IFileSink sink, Func<string, string, Task> sendError)
    {
        _sink = sink;
        _sendError = sendError;
    }

    /// <summary>Raised on the caller's context after a verified file is committed.</summary>
    public event Action<string>? FileReceived;

    /// <summary>Raised when a transfer fails; payload is an Arabic-friendly reason.</summary>
    public event Action<string>? TransferFailed;

    private sealed class Pending
    {
        public required IFileWriteSession Session;
        public required string Id;
        public required long Size;
        public int NextSeq;
        public long Written;
    }

    /// <summary>Handles one inbound control message whose "t" is "file".</summary>
    public async Task HandleAsync(JsonElement d, CancellationToken ct = default)
    {
        if (!d.TryGetProperty("op", out var opEl)) return;
        string? op = opEl.GetString();

        switch (op)
        {
            case "start":
                await OnStartAsync(d, ct).ConfigureAwait(false);
                break;
            case "chunk":
                await OnChunkAsync(d, ct).ConfigureAwait(false);
                break;
            case "end":
                await OnEndAsync(d, ct).ConfigureAwait(false);
                break;
            case "error":
                if (d.TryGetProperty("id", out var errId))
                {
                    Abort(errId.GetString() ?? string.Empty);
                }
                break;
        }
    }

    private async Task OnStartAsync(JsonElement d, CancellationToken ct)
    {
        string? id = GetString(d, "id");
        if (string.IsNullOrEmpty(id)) return;
        string name = GetString(d, "name") ?? "received.bin";
        long size = GetLong(d, "size");
        string? dir = GetString(d, "dir");
        if (dir is not null && dir != "to_pc") return; // outbound direction — not ours

        Abort(id); // a new start supersedes a stale transfer with the same id
        try
        {
            var session = _sink.OpenWrite(name);
            lock (_gate)
            {
                _open[id] = new Pending
                {
                    Session = session,
                    Id = id,
                    Size = size,
                };
            }
        }
        catch (Exception ex)
        {
            await FailAsync(id, "open_failed", ex.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task OnChunkAsync(JsonElement d, CancellationToken ct)
    {
        string? id = GetString(d, "id");
        if (string.IsNullOrEmpty(id)) return;

        Pending? pending;
        lock (_gate) _open.TryGetValue(id, out pending);
        if (pending is null) return; // unknown id — drop

        int seq = (int)GetLong(d, "seq");
        if (seq != pending.NextSeq)
        {
            await FailAsync(id, "invalid_chunk",
                $"Unexpected chunk seq {seq} (expected {pending.NextSeq}).", ct)
                .ConfigureAwait(false);
            return;
        }

        string? dataB64 = GetString(d, "data");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(dataB64 ?? string.Empty);
        }
        catch (FormatException)
        {
            await FailAsync(id, "invalid_chunk", "Malformed base64 chunk.", ct)
                .ConfigureAwait(false);
            return;
        }

        if (pending.Size > 0 && pending.Written + bytes.Length > pending.Size)
        {
            await FailAsync(id, "size_mismatch", "Chunk exceeds declared size.", ct)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            pending.Session.Write(bytes);
            pending.NextSeq++;
            pending.Written += bytes.Length;
        }
        catch (Exception ex)
        {
            await FailAsync(id, "write_failed", ex.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task OnEndAsync(JsonElement d, CancellationToken ct)
    {
        string? id = GetString(d, "id");
        if (string.IsNullOrEmpty(id)) return;

        Pending? pending;
        lock (_gate)
        {
            if (!_open.Remove(id, out pending)) return;
        }

        string? sha = GetString(d, "sha256");
        if (string.IsNullOrEmpty(sha))
        {
            await DisposeQuietlyAsync(pending).ConfigureAwait(false);
            await FailAsync(id, "hash_mismatch", "Missing sha256.", ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await pending.Session.CommitAsync(sha, ct).ConfigureAwait(false);
            await pending.Session.DisposeAsync().ConfigureAwait(false);
            string path = pending.Session.FinalPath;
            TransferFailedIfSizeMismatch(pending);
            FileReceived?.Invoke(path);
        }
        catch (InvalidDataException)
        {
            await DisposeQuietlyAsync(pending).ConfigureAwait(false);
            await FailAsync(id, "hash_mismatch", "SHA-256 verification failed.", ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DisposeQuietlyAsync(pending).ConfigureAwait(false);
            await FailAsync(id, "write_failed", ex.Message, ct).ConfigureAwait(false);
        }
    }

    private void TransferFailedIfSizeMismatch(Pending pending)
    {
        if (pending.Size > 0 && pending.Written != pending.Size)
        {
            TransferFailed?.Invoke($"استُلم {pending.Written} من أصل {pending.Size} بايت.");
        }
    }

    /// <summary>Aborts every in-flight transfer (session stopped / app closing).</summary>
    public void AbortAll()
    {
        List<Pending> pending;
        lock (_gate)
        {
            pending = _open.Values.ToList();
            _open.Clear();
        }
        foreach (var p in pending)
        {
            _ = p.Session.DisposeAsync();
        }
    }

    private void Abort(string id)
    {
        Pending? pending;
        lock (_gate)
        {
            if (!_open.Remove(id, out pending)) return;
        }
        _ = pending.Session.DisposeAsync();
    }

    private async Task FailAsync(string id, string reason, string detail, CancellationToken ct)
    {
        Abort(id);
        TransferFailed?.Invoke(reason switch
        {
            "hash_mismatch" => "فشل التحقق من سلامة الملف (SHA-256).",
            "invalid_chunk" => "وصلت قطعة ملف غير صالحة.",
            "size_mismatch" => "حجم الملف لم يطابق ما أعلنه الهاتف.",
            "open_failed" => "تعذّر حفظ الملف على القرص.",
            _ => "تعذّر استلام الملف.",
        });
        try
        {
            await _sendError(id, reason).ConfigureAwait(false);
        }
        catch
        {
            // The channel may already be gone — the UI message still surfaced.
        }
    }

    private static async Task DisposeQuietlyAsync(Pending pending)
    {
        try { await pending.Session.DisposeAsync().ConfigureAwait(false); }
        catch { /* best effort */ }
    }

    private static string? GetString(JsonElement d, string name) =>
        d.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static long GetLong(JsonElement d, string name) =>
        d.TryGetProperty(name, out var el) &&
        el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v) ? v : 0;
}
