using System.Security.Cryptography;

namespace SignalServer.Services;

/// <summary>
/// Loads the master encryption key and the JWT signing key.
/// Precedence: environment (PB__MASTER_KEY / PB__JWT_KEY) → data/keys.json →
/// auto-generated and persisted to data/keys.json with a warning (see docs/04 §3.3).
/// </summary>
public sealed class KeyStore
{
    public byte[] MasterKey { get; }
    public byte[] JwtKey { get; }

    private KeyStore(byte[] masterKey, byte[] jwtKey)
    {
        MasterKey = masterKey;
        JwtKey = jwtKey;
    }

    public static KeyStore Load(IConfiguration configuration, string dataDirectory, ILogger logger)
    {
        Directory.CreateDirectory(dataDirectory);
        string keysPath = Path.Combine(dataDirectory, "keys.json");

        byte[] master = LoadKey(configuration, "PB:MASTER_KEY", keysPath, "masterKey", logger);
        byte[] jwt = LoadKey(configuration, "PB:JWT_KEY", keysPath, "jwtKey", logger);
        return new KeyStore(master, jwt);
    }

    private static byte[] LoadKey(IConfiguration configuration, string envKey,
        string keysPath, string jsonProperty, ILogger logger)
    {
        string? fromEnv = configuration[envKey];
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            byte[] key = DecodeKey(fromEnv, envKey);
            Persist(keysPath, jsonProperty, fromEnv, logger);
            return key;
        }

        var stored = ReadStoredKeys(keysPath);
        if (stored.TryGetValue(jsonProperty, out string? storedB64) && !string.IsNullOrWhiteSpace(storedB64))
        {
            return DecodeKey(storedB64, jsonProperty);
        }

        // Auto-generate, persist and warn — per docs/04 §9.
        byte[] fresh = RandomNumberGenerator.GetBytes(32);
        string b64 = Convert.ToBase64String(fresh);
        stored[jsonProperty] = b64;
        WriteStoredKeys(keysPath, stored);
        logger.LogWarning(
            "Key {Key} was not set via environment variable {Env}; a random key was generated and persisted to {Path}.",
            jsonProperty, envKey, keysPath);
        return fresh;
    }

    private static byte[] DecodeKey(string value, string name)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(value.Trim());
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"Key '{name}' is not valid base64.", ex);
        }
        if (key.Length != 32)
        {
            throw new InvalidOperationException(
                $"Key '{name}' must decode to exactly 32 bytes, got {key.Length}.");
        }
        return key;
    }

    private static Dictionary<string, string> ReadStoredKeys(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    result[prop.Name] = prop.Value.GetString() ?? "";
                }
                return result;
            }
        }
        catch (Exception ex)
        {
            // Corrupt keys.json: fall through and regenerate.
            Console.Error.WriteLine($"Warning: could not read {path}: {ex.Message}");
        }
        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static void WriteStoredKeys(string path, Dictionary<string, string> keys)
    {
        var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(keys, options));
    }

    private static void Persist(string path, string property, string value, ILogger logger)
    {
        var stored = ReadStoredKeys(path);
        if (stored.TryGetValue(property, out string? existing) && existing == value)
        {
            return;
        }
        stored[property] = value;
        WriteStoredKeys(path, stored);
        logger.LogInformation("Persisted {Key} from environment to {Path}.", property, path);
    }
}
