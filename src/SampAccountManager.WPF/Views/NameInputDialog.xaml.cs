using System.Windows;

namespace SampAccountManager.WPF.Views;

public partial class NameInputDialog : Window
{
    public NameInputDialog(string? initial = null)
    {
        InitializeComponent();
        NameBox.Text = initial ?? "";
        NameBox.Focus();
    }

    public string Value => NameBox.Text.Trim();

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Value.Length == 0) { MessageBox.Show("Introdu un nume.", "Finante", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
