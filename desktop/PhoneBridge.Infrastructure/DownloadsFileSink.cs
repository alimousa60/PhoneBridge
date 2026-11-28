using System.Security.Cryptography;
using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// Receives files into Downloads\PhoneBridge with atomic temp-then-rename and
/// SHA-256 verification on commit (docs/05 §5.2 file transfer, PC side).
/// </summary>
public sealed class DownloadsFileSink : IFileSink
{
    public DownloadsFileSink(string? rootDirectory = null)
    {
        RootDirectory = rootDirectory ?? DefaultRoot();
        Directory.CreateDirectory(RootDirectory);
    }

    public string RootDirectory { get; }

    public static string DefaultRoot()
    {
        string downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(downloads))
        {
            // Portable/locked-down accounts: fall back to local app data.
            downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PhoneBridge");
        }
        return Path.Combine(downloads, "PhoneBridge");
    }

    public IFileWriteSession OpenWrite(string fileName) =>
        new FileWriteSession(RootDirectory, Sanitize(fileName));

    private static string Sanitize(string fileName)
    {
        // Strip any path components the sender may have included, then the
        // characters Windows forbids in file names.
        fileName = Path.GetFileName(fileName ?? string.Empty);
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(c, '_');
        }
        fileName = fileName.Trim().TrimEnd('.');
        if (fileName.Length == 0) fileName = "received.bin";
        if (fileName.Length > 180)
        {
            string ext = Path.GetExtension(fileName);
            fileName = Path.Combine(
                Path.GetFileNameWithoutExtension(fileName)[..150] + ext);
        }
        return fileName;
    }

    private sealed class FileWriteSession : IFileWriteSession
    {
        private readonly string _tempPath;
        private FileStream? _stream;
        private bool _committed;

        public FileWriteSession(string root, string fileName)
        {
            FinalPath = UniquePath(root, fileName);
            _tempPath = FinalPath + ".part";
            _stream = new FileStream(_tempPath, FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
        }

        public string FinalPath { get; }

        public void Write(ReadOnlySpan<byte> data)
        {
            var stream = _stream ?? throw new ObjectDisposedException(nameof(FileWriteSession));
            stream.Write(data);
        }

        public async Task CommitAsync(string expectedSha256Hex, CancellationToken ct = default)
        {
            var stream = _stream ?? throw new ObjectDisposedException(nameof(FileWriteSession));
            ArgumentNullException.ThrowIfNullOrWhiteSpace(expectedSha256Hex);

            await stream.FlushAsync(ct).ConfigureAwait(false);
            stream.Seek(0, SeekOrigin.Begin);
            using var sha = SHA256.Create();
            byte[] actual = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
            string actualHex = Convert.ToHexString(actual).ToLowerInvariant();

            // Close before the rename — Windows refuses to move open files.
            await stream.DisposeAsync().ConfigureAwait(false);
            _stream = null;

            if (!string.Equals(actualHex, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(_tempPath);
                throw new InvalidDataException(
                    $"SHA-256 mismatch: expected {expectedSha256Hex}, got {actualHex}.");
            }

            File.Move(_tempPath, FinalPath, overwrite: false);
            _committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (_stream is not null)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
                _stream = null;
            }
            if (!_committed)
            {
                // Aborted (or never committed): no partial files left behind.
                TryDelete(_tempPath);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* best effort */ }
        }

        private static string UniquePath(string root, string fileName)
        {
            string name = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string candidate = Path.Combine(root, fileName);
            int n = 1;
            while (File.Exists(candidate) || File.Exists(candidate + ".part"))
            {
                candidate = Path.Combine(root, $"{name} ({n}){ext}");
                n++;
            }
            return candidate;
        }
    }
}
