using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using SampAccountManager.Core;
using SampAccountManager.Models;
using SampAccountManager.Services;
using SampAccountManager.WPF.Infrastructure;
using SampAccountManager.WPF.Views;

namespace SampAccountManager.WPF.ViewModels;

public sealed class VpnProfileRow : ObservableObject
{
    private readonly AppServices _s;
    public VpnProfile Profile { get; }
    public VpnProfileRow(AppServices s, VpnProfile profile) { _s = s; Profile = profile; }

    public string Name => Profile.Name;
    public string PublicIpText => string.IsNullOrWhiteSpace(Profile.PublicIp) ? "IP public nespecificat" : "IP public: " + Profile.PublicIp;
    public string EndpointText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Profile.PiaRegionId))
                return $"PIA: {Profile.PiaRegionName} · configuratie generata automat la conectare";
            if (!WireGuardConfigParser.TryParse(Profile.ConfigText, out var c, out _))
                return "Config invalid / decriptat imposibil";
            return $"IP local: {c.LocalIp}   ·   Endpoint: {c.Endpoint}";
        }
    }
    public string AccountsText
    {
        get
        {
            var names = _s.Accounts.Items.Where(a => a.VpnProfileId == Profile.Id).Select(a => a.Nickname).ToList();
            return names.Count == 0 ? "Niciun cont asociat" : "Conturi: " + string.Join(", ", names);
        }
    }
    public string StatusText => _s.Vpn.Status(Profile);

    public void Refresh()
    {
        foreach (var n in new[] { nameof(Name), nameof(PublicIpText), nameof(EndpointText), nameof(AccountsText), nameof(StatusText) })
            OnPropertyChanged(n);
    }
}

/// <summary>Pagina de configurare a tunelurilor WireGuard (IP-uri dedicate PIA).</summary>
public sealed class VpnProfilesViewModel : ObservableObject
{
    private readonly AppServices _s;
    private VpnProfileRow? _selected;
    private PiaRegion? _selectedPiaRegion;
    private string _piaSearch = "";

    public ObservableCollection<VpnProfileRow> Rows { get; } = new();
    public ObservableCollection<PiaRegion> PiaRegions { get; } = new();
    public ICollectionView PiaRegionsView { get; }

    public string PiaSearch
    {
        get => _piaSearch;
        set { if (Set(ref _piaSearch, value)) PiaRegionsView.Refresh(); }
    }

    public VpnProfilesViewModel(AppServices s)
    {
        _s = s;
        PiaRegionsView = CollectionViewSource.GetDefaultView(PiaRegions);
        PiaRegionsView.Filter = o => o is PiaRegion r &&
            (_piaSearch.Length == 0 || r.Display.Contains(_piaSearch, StringComparison.OrdinalIgnoreCase));
        AddCommand = new RelayCommand(Add);
        EditCommand = new RelayCommand(Edit, () => Selected != null);
        DeleteCommand = new RelayCommand(Delete, () => Selected != null);
        RefreshCommand = new RelayCommand(RefreshStatus);
        LoadPiaCommand = new RelayCommand(() => _ = RefreshPiaRegionsAsync());
        CreatePiaCommand = new RelayCommand(CreatePia, () => SelectedPiaRegion != null);
        RemovePiaRegionCommand = new RelayCommand(p => RemovePiaRegion(p as PiaRegion));
        RestorePiaRegionsCommand = new RelayCommand(RestorePiaRegions);
        Reload();
        if (_s.Pia.HasCredentials) _ = RefreshPiaRegionsAsync();
    }

    public ICommand AddCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand LoadPiaCommand { get; }
    public ICommand CreatePiaCommand { get; }
    public ICommand RemovePiaRegionCommand { get; }
    public ICommand RestorePiaRegionsCommand { get; }

    public PiaRegion? SelectedPiaRegion
    {
        get => _selectedPiaRegion;
        set { if (Set(ref _selectedPiaRegion, value)) ((RelayCommand)CreatePiaCommand).Raise(); }
    }
    public string PiaInfo => _s.Pia.HasCredentials
        ? $"Cont PIA configurat ({_s.Pia.Regions.Count} regiuni in cache)."
        : "Introdu credentialele PIA in pagina Settings pentru a alege regiuni.";

    public VpnProfileRow? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            ((RelayCommand)EditCommand).Raise();
            ((RelayCommand)DeleteCommand).Raise();
        }
    }

    public string StatusHeader =>
        $"WireGuard intern (fara wireguard.exe): {(_s.Vpn.HasWintun ? "wintun.dll prezent" : "wintun.dll LIPSESTE")}" +
        $"   ·   Administrator: {(_s.Vpn.IsAdministrator ? "da" : "nu — reporneste aplicatia ca Administrator")}";

    public void Reload()
    {
        Rows.Clear();
        foreach (var p in _s.VpnProfiles.Items.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)) Rows.Add(new VpnProfileRow(_s, p));
        Selected = Rows.FirstOrDefault();
        OnPropertyChanged(nameof(StatusHeader));
    }

    public void RefreshStatus()
    {
        foreach (var r in Rows) r.Refresh();
        OnPropertyChanged(nameof(StatusHeader));
    }

    public async Task RefreshPiaRegionsAsync()
    {
        try
        {
            var regions = await _s.Pia.GetRegionsAsync(force: true);
            PiaRegions.Clear();
            foreach (var r in regions) PiaRegions.Add(r);
            PiaRegionsView.Refresh();
            SelectedPiaRegion = PiaRegions.FirstOrDefault();
            OnPropertyChanged(nameof(PiaInfo));
            _s.AddActivity($"Regiuni PIA Incarcate: {regions.Count}");
        }
        catch (Exception ex) { _s.AddActivity("Eroare la incarcarea regiunilor PIA: " + ex.Message); }
    }

    private void CreatePia()
    {
        if (SelectedPiaRegion is not { } region) return;
        var p = _s.VpnProfiles.AddPia(region);
        Reload();
        Selected = Rows.FirstOrDefault(r => r.Profile.Id == p.Id);
        _s.AddActivity($"Profil PIA adaugat: {p.Name}");
    }

    private void RemovePiaRegion(PiaRegion? region)
    {
        if (region == null) return;
        if (MessageBox.Show($"Elimini regiunea PIA '{region.Name}' din lista?\nNu va mai aparea la incarcarea regiunilor (pana cand apezi Readuga regiuni).",
                "Regiuni PIA", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _s.Pia.HideRegion(region.Id);
        PiaRegions.Remove(region);
        PiaRegionsView.Refresh();
        if (ReferenceEquals(SelectedPiaRegion, region)) SelectedPiaRegion = PiaRegions.FirstOrDefault();
        OnPropertyChanged(nameof(PiaInfo));
        _s.AddActivity($"Regiune PIA eliminata: {region.Name}");
    }

    private void RestorePiaRegions()
    {
        _s.Pia.RestoreAllRegions();
        _ = RefreshPiaRegionsAsync();
    }

    private void Add()
    {
        var dlg = new VpnProfileDialog(null, (name, config, id) => _s.VpnProfiles.Validate(name, config, id));
        if (dlg.ShowDialog() != true) return;
        var p = _s.VpnProfiles.Add(dlg.ProfileName, dlg.PublicIp, dlg.Config);
        Reload();
        Selected = Rows.FirstOrDefault(r => r.Profile.Id == p.Id);
        _s.AddActivity($"Profil VPN adaugat: {p.Name} ({p.PublicIp})");
    }

    private void Edit()
    {
        if (Selected == null) return;
        var p = Selected.Profile;
        var dlg = new VpnProfileDialog(p, (name, config, id) => _s.VpnProfiles.Validate(name, config, id));
        if (dlg.ShowDialog() != true) return;
        _s.VpnProfiles.Update(p, dlg.ProfileName, dlg.PublicIp, dlg.Config);
        Reload();
        Selected = Rows.FirstOrDefault(r => r.Profile.Id == p.Id);
        _s.AddActivity($"Profil VPN modificat: {p.Name}");
    }

    private void Delete()
    {
        if (Selected == null) return;
        var p = Selected.Profile;
        if (_s.Sessions.Sessions.Any(c => c.Machine.IsActive && c.VpnProfile?.Id == p.Id))
        {
            MessageBox.Show("Profilul este folosit de o sesiune activa. Deconecteaza contul intai.", "Stergere profil VPN",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var accounts = _s.Accounts.Items.Where(a => a.VpnProfileId == p.Id).ToList();
        var extra = accounts.Count == 0 ? "" : $"\n{accounts.Count} cont(uri) vor reveni la iesirea directa.";
        if (MessageBox.Show($"Stergi profilul VPN {p.Name}?{extra}", "Stergere profil VPN",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        foreach (var a in accounts) a.VpnProfileId = null;
        _s.Accounts.Persist();
        _s.VpnProfiles.Remove(p);
        Reload();
        _s.AddActivity($"Profil VPN sters: {p.Name}");
    }
}
