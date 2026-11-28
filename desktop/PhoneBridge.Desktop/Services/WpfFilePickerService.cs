namespace PhoneBridge.Desktop.Services;

/// <summary>
/// File picker abstraction so ViewModels never touch WPF dialog types.
/// Desktop implementation uses Microsoft.Win32.OpenFileDialog.
/// </summary>
public interface IFilePickerService
{
    /// <summary>Returns the selected path or null when cancelled.</summary>
    string? PickFile(string title);
}

public sealed class WpfFilePickerService : IFilePickerService
{
    public string? PickFile(string title)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = title,
            CheckFileExists = true,
            Multiselect = false,
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
