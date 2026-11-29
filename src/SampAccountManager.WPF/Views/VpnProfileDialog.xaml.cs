using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using SampAccountManager.Models;

namespace SampAccountManager.WPF.Views;

public partial class VpnProfileDialog : Window
{
    private readonly Func<string, string, Guid?, string?> _validate;
    private readonly Guid? _id;

    public string ProfileName => NameBox.Text.Trim();
    public string PublicIp => PublicIpBox.Text.Trim();
    public string Config => ConfigBox.Text.Trim();

    public VpnProfileDialog(VpnProfile? existing, Func<string, string, Guid?, string?> validate)
    {
        InitializeComponent();
        _validate = validate;
        _id = existing?.Id;
        Owner = Application.Current.MainWindow;
        if (existing == null)
        {
            Heading.Text = "Profil VPN nou";
        }
        else
        {
            Heading.Text = "Editeaza profil VPN";
            NameBox.Text = existing.Name;
            PublicIpBox.Text = existing.PublicIp;
            ConfigBox.Text = existing.ConfigText;
        }
        NameBox.Focus();
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Alege fisierul WireGuard (.conf)",
            Filter = "WireGuard config (*.conf)|*.conf|Toate fisierele (*.*)|*.*",
        };
        if (ofd.ShowDialog() != true) return;
        try
        {
            ConfigBox.Text = File.ReadAllText(ofd.FileName).Trim();
            if (string.IsNullOrWhiteSpace(NameBox.Text))
                NameBox.Text = Path.GetFileNameWithoutExtension(ofd.FileName);
            if (string.IsNullOrWhiteSpace(PublicIpBox.Text))
            {
                var m = Regex.Match(ConfigBox.Text, @"Endpoint\s*=\s*([^:\s]+):\d+", RegexOptions.IgnoreCase);
                if (m.Success) PublicIpBox.Text = m.Groups[1].Value;
            }
        }
        catch (Exception ex)
        {
            ErrorText.Text = "Nu pot citi fisierul: " + ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var err = _validate(ProfileName, Config, _id);
        if (err != null)
        {
            ErrorText.Text = err;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }
}
