using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Oylik.Desktop.Views;

namespace Oylik.Desktop.V2;

/// <summary>
/// B2.1 Oylik jadvali: Excel kabi tahrir (<see cref="GridEditing"/> — tez terish buferi, Enter/Tab), Аванс katagi/F2 — avanslar,
/// Delete — qatorni olib tashlash (R10), Ctrl+F — qidiruv.
/// </summary>
public partial class PayrollPage : UserControl
{
    private bool _editing;
    private readonly DataGridColumn _advanceColumn;
    private readonly DataGridColumn _attendanceColumn;
    private readonly DataGridColumn _dailyColumn;
    private readonly DataGridColumn _daysColumn;
    private PayrollPageViewModel? _subscribed;

    public PayrollPage()
    {
        InitializeComponent();
        _advanceColumn = Column("advance");
        _attendanceColumn = Column("attendance");
        _dailyColumn = Column("daily");
        _daysColumn = Column("days");
        Grid.BeginningEdit += (_, e) =>
        {
            // H9: jadvalli qatorda Summa (soatlik stavka) va Kun (soat) hisoblanadi — tahrirlanmaydi
            if (e.Row.DataContext is PayrollLineRow { IsSchedule: true } && (e.Column == _dailyColumn || e.Column == _daysColumn))
            {
                e.Cancel = true;
                return;
            }
            _editing = true;
        };
        GridEditing.Attach(Grid, () => Vm is { IsGridReadOnly: false });
        Grid.CellEditEnded += (_, _) => _editing = false;
        Grid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        Grid.CellPointerPressed += OnCellPointerPressed;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Grid.LayoutUpdated += (_, _) => SyncFooter();
        DataContextChanged += (_, _) =>
        {
            if (_subscribed is not null)
                _subscribed.PropertyChanged -= OnVmChanged;
            _subscribed = Vm;
            if (_subscribed is null)
                return;
            _subscribed.PropertyChanged += OnVmChanged;
            _attendanceColumn.IsVisible = _subscribed.HasAttendance;
        };
    }

    private DataGridColumn Column(string tag) => Grid.Columns.First(c => Equals(c.Tag, tag));

    private PayrollPageViewModel? Vm => DataContext as PayrollPageViewModel;

    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PayrollPageViewModel.HasAttendance) && Vm is { } vm)
            _attendanceColumn.IsVisible = vm.HasAttendance;
    }

    /// <summary>JAMI qatori ustunlari DataGrid ustunlari bilan bir xil kenglikda (Davomat ko'rinsa/yashirilsa ham).</summary>
    private void SyncFooter()
    {
        var defs = Footer.ColumnDefinitions;
        for (int i = 0; i < Grid.Columns.Count && i < defs.Count; i++)
        {
            var column = Grid.Columns[i];
            var width = column.IsVisible ? column.ActualWidth : 0;
            if (double.IsNaN(width) || width < 0)
                continue;
            if (defs[i].Width.IsAbsolute && Math.Abs(defs[i].Width.Value - width) < 0.5)
                continue;
            defs[i].Width = new GridLength(width);
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    /// <summary>Аванс katagiga bir marta bosish → Avanslar oynasi.</summary>
    private void OnCellPointerPressed(object? sender, DataGridCellPointerPressedEventArgs e)
    {
        if (Vm is null || e.Column != _advanceColumn || e.Row.DataContext is not PayrollLineRow row)
            return;
        if (!e.PointerPressedEventArgs.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        e.PointerPressedEventArgs.Handled = true;
        Dispatcher.UIThread.Post(() => Vm.OpenAdvancesCommand.Execute(row));
    }

    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null || _editing || e.Source is TextBox)
            return;
        if (e.Key == Key.F2 && Grid.CurrentColumn == _advanceColumn && Grid.SelectedItem is PayrollLineRow row)
        {
            Vm.OpenAdvancesCommand.Execute(row);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && Grid.SelectedItem is PayrollLineRow toRemove && Vm.CanEditOpen)
        {
            Vm.RemoveLineCommand.Execute(toRemove);
            e.Handled = true;
        }
    }
}
