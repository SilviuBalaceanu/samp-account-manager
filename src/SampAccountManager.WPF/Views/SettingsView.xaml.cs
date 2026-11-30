using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using SampAccountManager.WPF.ViewModels;

namespace SampAccountManager.WPF.Views;

public partial class SettingsView : UserControl
{
    private INotifyPropertyChanged? _subscribed;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Subscribe(DataContext as INotifyPropertyChanged);
        Subscribe(DataContext as INotifyPropertyChanged);
    }

    private void Subscribe(INotifyPropertyChanged? vm)
    {
        if (ReferenceEquals(vm, _subscribed)) return;
        if (_subscribed != null) _subscribed.PropertyChanged -= OnVmPropertyChanged;
        _subscribed = vm;
        if (vm != null) vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs a)
    {
        if (a.PropertyName != nameof(SettingsViewModel.PiaPassword)) return;
        // Folosim sender-ul (VM-ul la care suntem abonati), nu DataContext-ul curent,
        // care poate fi null in timpul unei schimbari -> NullReferenceException.
        if (sender is SettingsViewModel vm && string.IsNullOrEmpty(vm.PiaPassword) &&
            PiaPassBox.Password.Length > 0)
            PiaPassBox.Password = "";
    }

    /// <summary>PasswordBox nu se poate lega direct la un ViewModel; trimitem valoarea la Set.</summary>
    private void PiaPassBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm) vm.PiaPassword = PiaPassBox.Password;
    }
}
