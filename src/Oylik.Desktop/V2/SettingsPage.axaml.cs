using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Oylik.Desktop.V2;

public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
        // B2.8: ulanish kodini buferga — oynaning Clipboard'i (VM UI'siz)
        DataContextChanged += (_, _) =>
        {
            if (DataContext is SettingsPageViewModel vm)
                vm.CopyToClipboard = text => TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
        };
    }

    /// <summary>Tarmoq nomi: Enter — saqlash, Esc — bekor.</summary>
    private void OnBranchKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: BranchRowV2 row })
            return;
        if (e.Key == Key.Enter)
        {
            _ = row.CommitAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            row.NameText = row.Dto.Name;
            e.Handled = true;
        }
    }

    private void OnBranchLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: BranchRowV2 row })
            _ = row.CommitAsync();
    }
}
