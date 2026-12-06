using Oylik.Desktop.Views;

namespace Oylik.Desktop.V2;

public partial class V2AdvancesWindow : DialogWindow
{
    public V2AdvancesWindow()
    {
        InitializeComponent();
        Opened += (_, _) => AmountBox.Focus();
    }
}
