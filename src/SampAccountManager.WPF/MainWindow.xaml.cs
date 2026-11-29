using System.ComponentModel;
using System.Windows;
using SampAccountManager.WPF.ViewModels;

namespace SampAccountManager.WPF;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _vm;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        var services = new AppServices(App.InstallRoot);
        _vm = new ShellViewModel(services);
        DataContext = _vm;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_closing) { base.OnClosing(e); return; }
        if (_vm.HasDirtyData)
        {
            var r = MessageBox.Show("Ai modificari nesalvate (salvarea automata e oprita). Le salvezi acum?", "Inchidere",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (r == MessageBoxResult.Yes)
            {
                try { _vm.Services.Settings.Save(); _vm.Services.Accounts.Save(); _vm.Services.Servers.Save(); }
                catch (Exception ex) { MessageBox.Show("Salvarea a esuat: " + ex.Message, "Inchidere", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        }
        // Oprim curat sesiunile inainte de inchidere, dar NU anulam Close():
        // utilizatorul trebuie sa inchida aplicatia dintr-o singura apasare pe X.
        // Curatena e limitata la 6 s (StopAsync forteaza kill-ul dupa acest timp).
        _closing = true;
        IsEnabled = false;
        try
        {
            var all = _vm.Services.Sessions.DisconnectAllAsync();
            all.Wait(TimeSpan.FromSeconds(6));
        }
        catch { }
        try { _vm.Services.Sessions.Dispose(); } catch { }
        base.OnClosing(e);
    }
}
