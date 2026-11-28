namespace PhoneBridge.Core.Interfaces;

/// <summary>Clipboard access (STA). Desktop implementation uses System.Windows.Clipboard.</summary>
public interface IClipboardService
{
    string? GetText();

    void SetText(string text);
}

/// <summary>Modal confirmations. Desktop implementation uses MessageBox.</summary>
public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message);

    void ShowError(string title, string message);

    void ShowInfo(string title, string message);
}
