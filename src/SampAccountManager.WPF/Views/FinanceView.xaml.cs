using System.Windows.Controls;

namespace SampAccountManager.WPF.Views;

public partial class FinanceView : UserControl
{
    public FinanceView()
    {
        InitializeComponent();
        Loaded += (_, _) => RootScroll.ScrollToTop();
    }
}
