using System.Windows;
using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Desktop.Services;

/// <summary>
/// <see cref="ITotpCodeProvider"/> — modal 6-digit code dialog shown when the
/// server answers 403 mfa_required for purpose=session (docs/05 §3.2).
/// </summary>
public sealed class TotpCodeProvider : ITotpCodeProvider
{
    public Task<string?> RequestCodeAsync(CancellationToken ct = default)
    {
        string? code = null;
        void Show()
        {
            var dialog = new Views.Dialogs.TotpDialog
            {
                Owner = Application.Current?.MainWindow,
            };
            bool? ok = dialog.ShowDialog();
            code = ok == true ? dialog.Code : null;
        }

        var app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess()) Show();
        else app.Dispatcher.Invoke(Show);

        return Task.FromResult(code);
    }
}
