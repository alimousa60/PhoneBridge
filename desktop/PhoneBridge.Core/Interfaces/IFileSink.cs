namespace PhoneBridge.Core.Interfaces;

/// <summary>
/// Writes incoming file transfers to disk (implementation:
/// Downloads\PhoneBridge\ per the project spec) with atomic temp-then-rename.
/// </summary>
public interface IFileSink
{
    /// <summary>Root directory where received files land.</summary>
    string RootDirectory { get; }

    /// <summary>
    /// Opens a write session for an incoming file. Caller writes all bytes,
    /// then calls <see cref="IFileWriteSession.CommitAsync"/> with the expected
    /// SHA-256 hex; mismatch or dispose-without-commit aborts and deletes partial data.
    /// </summary>
    IFileWriteSession OpenWrite(string fileName);
}

public interface IFileWriteSession : IAsyncDisposable
{
    string FinalPath { get; }

    void Write(ReadOnlySpan<byte> data);

    /// <summary>Flushes, verifies SHA-256 (hex, case-insensitive) and moves into place.</summary>
    Task CommitAsync(string expectedSha256Hex, CancellationToken ct = default);
}
