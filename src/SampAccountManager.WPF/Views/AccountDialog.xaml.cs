using System.Windows;
using SampAccountManager.Models;

namespace SampAccountManager.WPF.Views;

/// <summary>Optiunea "Fara VPN" (Id null) sau un profil WireGuard existent.</summary>
public sealed class VpnOption
{
    public Guid? Id { get; set; }
    public string Name { get; set; } = "";
}

public partial class AccountDialog : Window
{
    private readonly Func<string, string, Guid?, string?> _validate;
    private readonly Guid? _id;

    public string Nickname => NickBox.Text.Trim();
    /// <summary>La editare, gol = parola ramane neschimbata.</summary>
    public string Password => PassBox.Password;
    public string Notes => NotesBox.Text.Trim();
    public Guid? VpnProfileId => (VpnCombo.SelectedItem as VpnOption)?.Id;

    public AccountDialog(Account? existing, Func<string, string, Guid?, string?> validate, IEnumerable<VpnProfile> vpnProfiles)
    {
        InitializeComponent();
        _validate = validate;
        var options = new List<VpnOption> { new() { Id = null, Name = "Fara VPN (iesire directa)" } };
        options.AddRange(vpnProfiles.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new VpnOption { Id = p.Id, Name = $"{p.Name}  [{p.PublicIp}]" }));
        VpnCombo.ItemsSource = options;
        VpnCombo.SelectedItem = options.FirstOrDefault(o => o.Id == existing?.VpnProfileId) ?? options[0];
        _id = existing?.Id;
        Owner = Application.Current.MainWindow;
        if (existing == null)
        {
            Heading.Text = "Cont nou";
        }
        else
        {
            Heading.Text = "Editeaza cont";
            NickBox.Text = existing.Nickname;
            NotesBox.Text = existing.Notes;
            PassLabel.Text = "Parola noua (lasa gol ca sa pastrezi parola actuala)";
        }
        NickBox.Focus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var err = _validate(Nickname, Password, _id);
        if (err != null)
        {
            ErrorText.Text = err;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }
}
