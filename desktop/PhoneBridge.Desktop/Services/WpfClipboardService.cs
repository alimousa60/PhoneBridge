using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Desktop.Services;

/// <summary><see cref="IClipboardService"/> over System.Windows.Clipboard (STA, UI thread).</summary>
public sealed class WpfClipboardService : IClipboardService
{
    public string? GetText()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText()
                ? System.Windows.Clipboard.GetText()
                : null;
        }
        catch
        {
            // Clipboard busy (another app holds it) — treat as empty.
            return null;
        }
    }

    public void SetText(string text)
    {
        try
        {
            System.Windows.Clipboard.SetText(text ?? string.Empty);
        }
        catch
        {
            // Transient clipboard contention must never crash the session.
        }
    }
}
