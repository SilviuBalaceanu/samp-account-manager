using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SampAccountManager.WPF.ViewModels;

namespace SampAccountManager.WPF.Views;

public partial class SessionsView : UserControl
{
    public SessionsView() => InitializeComponent();

    private void ChatBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        // TextBox-ul sta in Border-ul cu DataContext = SessionRow, nu in cel al
        // UserControl-ului (SessionsViewModel). Folosim DataContext-ul lui box,
        // altfel Enter nu trimitea nimic si utilizatorul credea ca serverul ignora comanda.
        if (box.DataContext is SessionRow row && row.SendChatCommand.CanExecute(null))
        {
            row.SendChatCommand.Execute(null);
            e.Handled = true;
        }
    }
}
