using System.Windows;
using System.Windows.Controls;
using SampAccountManager.WPF.ViewModels;

namespace SampAccountManager.WPF.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    /// <summary>PasswordBox nu se poate lega direct la un ViewModel; trimitem valoarea la Set.</summary>
    private void PiaPassBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm) vm.PiaPassword = PiaPassBox.Password;
    }
}
