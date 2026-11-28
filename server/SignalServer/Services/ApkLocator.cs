namespace SignalServer.Services;

/// <summary>
/// Resolves the single APK file served by the wireless onboarding flow
/// (GET /download, docs/05 §3.6). The server never exposes a directory —
/// only this one fixed file, located via the Onboarding:ApkPath setting or
/// well-known build/packaging outputs. An explicit setting that points at a
/// missing file wins (→ unavailable) instead of silently falling back, so
/// operators get deterministic behaviour.
/// </summary>
public sealed class ApkLocator
{
    private readonly IConfiguration _config;

    public ApkLocator(IConfiguration config) => _config = config;

    /// <summary>Absolute path of the APK to serve, or null when unavailable.</summary>
    public string? Find()
    {
        string? configured = _config["Onboarding:ApkPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string path = Path.IsPathRooted(configured)
                ? configured
                : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), configured));
            return File.Exists(path) ? path : null;
        }

        foreach (string candidate in Candidates())
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        // Packaged layout (Phase 4): APK dropped next to the published server.
        yield return Path.Combine(AppContext.BaseDirectory, "PhoneBridge.apk");
        yield return Path.Combine(AppContext.BaseDirectory, "app.apk");

        // Dev tree: content root is the repo root (dotnet run from repo root)
        // or server/SignalServer (dotnet run --project … / WebApplicationFactory).
        string cwd = Directory.GetCurrentDirectory();
        yield return Path.Combine(cwd, "android", "app", "build", "outputs",
            "apk", "debug", "app-debug.apk");
        yield return Path.GetFullPath(Path.Combine(cwd, "..", "..", "android",
            "app", "build", "outputs", "apk", "debug", "app-debug.apk"));
    }
}
