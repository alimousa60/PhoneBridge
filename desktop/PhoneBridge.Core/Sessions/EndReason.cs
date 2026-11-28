namespace PhoneBridge.Core.Sessions;

/// <summary>Why a session ended (Element 4).</summary>
public enum EndReason
{
    /// <summary>Not ended (session is active or reconnecting).</summary>
    NotEnded,
    /// <summary>Normal user/app stop.</summary>
    Normal,
    /// <summary>Signaling/WebRTC connection lost.</summary>
    Disconnected,
    /// <summary>Idle timeout elapsed (no activity while Active/Reconnecting).</summary>
    IdleTimeout,
    /// <summary>Error during the session.</summary>
    Error,
    /// <summary>Session cancelled explicitly.</summary>
    Cancelled,
}
