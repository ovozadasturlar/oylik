using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace Oylik.Desktop.V2;

public partial class ShellWindow : Window
{
    public ShellWindow()
    {
        InitializeComponent();
        Views.NativeWindowIcon.Attach(this); // taskbar: exe ikonasi tizim o'lchamida (Avalonia 24 px ICON_BIG o'rniga)
        // Login maydonida Enter — parolga o'tish (parolda Enter — kirish, KeyBinding)
        LoginBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                PasswordBox.Focus();
                e.Handled = true;
            }
        };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is ShellViewModel vm)
                vm.PropertyChanged += OnViewModelChanged;
        };
    }

    /// <summary>Kirish ekrani ochilganda fokus: login tanish bo'lsa — parolga, aks holda loginga.</summary>
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.IsLogin) || sender is not ShellViewModel { IsLogin: true } vm)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (string.IsNullOrWhiteSpace(vm.Login))
                LoginBox.Focus();
            else
                PasswordBox.Focus();
        }, DispatcherPriority.Input);
    }
}
