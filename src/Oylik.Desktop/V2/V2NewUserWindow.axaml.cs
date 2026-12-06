using Oylik.Desktop.Views;

namespace Oylik.Desktop.V2;

public partial class V2NewUserWindow : DialogWindow
{
    public V2NewUserWindow()
    {
        InitializeComponent();
        Opened += (_, _) => LoginBox.Focus();
    }
}
