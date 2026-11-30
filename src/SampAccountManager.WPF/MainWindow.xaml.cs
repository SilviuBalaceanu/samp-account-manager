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
                try
                {
                    _vm.Services.Settings.Save();
                    _vm.Services.Accounts.Save();
                    _vm.Services.Servers.Save();
                    _vm.Services.VpnProfiles.Save();
                }
                catch (Exception ex) { MessageBox.Show("Salvarea a esuat: " + ex.Message, "Inchidere", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        }
        // Nu anulam Close(): utilizatorul inchide dintr-o singura apasare.
        // Curatenia sesiunilor si demontarea tunelurilor se fac in App.OnExit ->
        // Services.Dispose(). Un .Wait() aici ar bloca dispatcherul si ar
        // deadlocka continuarile async, cu 6 s de inghet la inchidere.
        _closing = true;
        base.OnClosing(e);
    }
}
