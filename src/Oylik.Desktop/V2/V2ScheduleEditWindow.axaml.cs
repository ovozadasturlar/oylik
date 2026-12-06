using Oylik.Desktop.Views;

namespace Oylik.Desktop.V2;

public partial class V2ScheduleEditWindow : DialogWindow
{
    public V2ScheduleEditWindow()
    {
        InitializeComponent();
        Opened += (_, _) => NameBox.Focus();
    }
}
