namespace PhoneBridge.Infrastructure;

/// <summary>URL helpers for the signaling channel (docs/05-protocol.md §4).</summary>
public static class SignalingUrls
{
    /// <summary>
    /// Converts the REST base URL (https://host:7443) into the WS endpoint
    /// (wss://host:7443/ws). A URL that already ends in /ws is returned unchanged.
    /// </summary>
    public static string WsUrl(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        var uri = new Uri(baseUrl.Trim().TrimEnd('/'));
        string scheme = uri.Scheme switch
        {
            "https" => "wss",
            "http" => "ws",
            _ => uri.Scheme,
        };
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/ws", StringComparison.OrdinalIgnoreCase))
        {
            return $"{scheme}://{uri.Authority}{path}";
        }
        return $"{scheme}://{uri.Authority}/ws";
    }
}
