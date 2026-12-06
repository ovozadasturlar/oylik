using Avalonia.Controls;
using Avalonia.Input;

namespace Oylik.Desktop.V2;

public partial class PeriodsPage : UserControl
{
    public PeriodsPage() => InitializeComponent();

    /// <summary>Qatorni ikki marta bosish — shu oy Oylik ekranida ochiladi.</summary>
    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is PeriodsPageViewModel vm && vm.OpenCommand.CanExecute(null))
            vm.OpenCommand.Execute(null);
    }
}
