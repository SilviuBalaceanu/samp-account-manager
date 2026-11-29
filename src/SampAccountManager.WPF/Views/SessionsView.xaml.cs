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
        if (DataContext is SessionRow row && row.SendChatCommand.CanExecute(null))
            row.SendChatCommand.Execute(null);
        e.Handled = true;
    }
}
