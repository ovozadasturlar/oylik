using Avalonia.Controls;

namespace Oylik.Desktop.V2;

/// <summary>B2.7: yangi o'rnatishning birinchi oynasi (<see cref="SetupViewModel"/>).</summary>
public partial class SetupWindow : Window
{
    public SetupWindow()
    {
        InitializeComponent();
        Icon = Views.AppIcon.Get();
        Views.NativeWindowIcon.Attach(this); // taskbar: exe ikonasi tizim o'lchamida
    }
}
