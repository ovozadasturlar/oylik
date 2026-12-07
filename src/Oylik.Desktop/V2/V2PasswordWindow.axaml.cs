using Oylik.Desktop.Views;

namespace Oylik.Desktop.V2;

public partial class V2PasswordWindow : DialogWindow
{
    public V2PasswordWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (DataContext is V2PasswordViewModel { IsSelf: true })
                CurrentBox.Focus();
            else
                NewBox.Focus();
        };
    }
}
