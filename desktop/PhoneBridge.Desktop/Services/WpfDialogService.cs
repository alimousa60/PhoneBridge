using System.Windows;
using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Desktop.Services;

/// <summary><see cref="IDialogService"/> over MessageBox, always owned by the main window.</summary>
public sealed class WpfDialogService : IDialogService
{
    private static Window? Owner => Application.Current?.MainWindow;

    public Task<bool> ConfirmAsync(string title, string message)
    {
        bool result = false;
        void Show()
        {
            result = MessageBox.Show(Owner!, message, title,
                MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        Run(Show);
        return Task.FromResult(result);
    }

    public void ShowError(string title, string message) =>
        Run(() => MessageBox.Show(Owner!, message, title,
            MessageBoxButton.OK, MessageBoxImage.Error));

    public void ShowInfo(string title, string message) =>
        Run(() => MessageBox.Show(Owner!, message, title,
            MessageBoxButton.OK, MessageBoxImage.Information));

    private static void Run(Action action)
    {
        var app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }
}
