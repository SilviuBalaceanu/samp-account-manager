using System.Windows;
using System.Windows.Controls;
using SampAccountManager.WPF.ViewModels;

namespace SampAccountManager.WPF.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is System.ComponentModel.INotifyPropertyChanged vm)
                vm.PropertyChanged += (_, a) =>
                {
                    // SavePia() goleste PiaPassword in VM: stergem si campul vizibil,
                    // altfel parola ramane afisata desi VM-ul crede ca a fost stearsa.
                    if (a.PropertyName == nameof(SettingsViewModel.PiaPassword) &&
                        string.IsNullOrEmpty(((SettingsViewModel)DataContext).PiaPassword) &&
                        PiaPassBox.Password.Length > 0)
                        PiaPassBox.Password = "";
                };
        };
    }

    /// <summary>PasswordBox nu se poate lega direct la un ViewModel; trimitem valoarea la Set.</summary>
    private void PiaPassBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm) vm.PiaPassword = PiaPassBox.Password;
    }
}
