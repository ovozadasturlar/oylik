using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Oylik.Desktop.Views;

namespace Oylik.Desktop.V2;

/// <summary>B2.2 Xodimlar jadvali: Excel kabi tahrir (GridEditing), Ctrl+N — yangi xodim, Delete — o'chirish/nofaol, Ctrl+F — qidiruv.</summary>
public partial class EmployeesPage : UserControl
{
    private EmployeesPageViewModel? _subscribed;
    private Guid? _pendingEditId;

    public EmployeesPage()
    {
        InitializeComponent();
        GridEditing.Attach(Grid, () => _subscribed?.CanEdit == true);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Grid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        DataContextChanged += (_, _) =>
        {
            if (_subscribed is not null)
                _subscribed.EditNameRequested -= EditName;
            _subscribed = DataContext as EmployeesPageViewModel;
            if (_subscribed is not null)
                _subscribed.EditNameRequested += EditName;
        };
    }

    private DataGridColumn NameColumn => Grid.Columns.First(c => Equals(c.Tag, "name"));

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_subscribed is not { } vm || e.KeyModifiers != KeyModifiers.Control)
            return;
        if (e.Key == Key.N)
        {
            e.Handled = true;
            Grid.CommitEdit();
            Dispatcher.UIThread.Post(() => vm.NewEmployeeCommand.Execute(null));
        }
        else if (e.Key == Key.F)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
    }

    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || e.KeyModifiers != KeyModifiers.None || e.Source is TextBox || _subscribed is not { } vm)
            return;
        if (Grid.SelectedItem is not EmployeeRow { IsEditing: false } row)
            return;
        e.Handled = true;
        _ = vm.DeleteAsync(row);
    }

    /// <summary>Yangi xodim: Ism katagi tahrirga ochiladi (faqat eng oxirgi so'rov; qator Id bo'yicha qayta topiladi).</summary>
    private void EditName(EmployeeRow requested)
    {
        var id = requested.Id;
        _pendingEditId = id;
        Dispatcher.UIThread.Post(() =>
        {
            if (_pendingEditId != id)
                return;
            _pendingEditId = null;
            if (_subscribed?.Rows.FirstOrDefault(r => r.Id == id) is not { } row)
                return;
            Grid.ScrollIntoView(row, NameColumn);
            Grid.SelectedItem = row;
            if (!ReferenceEquals(Grid.SelectedItem, row))
                return;
            Grid.CurrentColumn = NameColumn;
            Grid.Focus();
            Grid.BeginEdit();
        }, DispatcherPriority.Background);
    }
}
