using System.Windows;

namespace PhoneBridge.Desktop.Views.Dialogs;

public partial class TotpDialog : Window
{
    public TotpDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => CodeBox.Focus();
    }

    /// <summary>The 6-digit code entered by the user (empty when invalid).</summary>
    public string Code => CodeBox.Text.Trim();

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        // Keep the dialog open until a well-formed code is entered.
        if (Code.Length != 6 || Code.Any(c => c < '0' || c > '9'))
        {
            CodeBox.Focus();
            CodeBox.SelectAll();
            return;
        }
        DialogResult = true;
    }
}
