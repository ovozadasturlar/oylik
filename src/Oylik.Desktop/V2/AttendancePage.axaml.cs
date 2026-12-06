using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Oylik.Desktop.Resources;

namespace Oylik.Desktop.V2;

/// <summary>B2.3 Davomat: katakka bosish — kun tafsiloti; o'ng tugma — jadvalli xodim kun menyusi (Admin/Buxgalter); Ctrl+F — qidiruv.</summary>
public partial class AttendancePage : UserControl
{
    public AttendancePage()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;
                SearchBox.Focus();
                SearchBox.SelectAll();
            }
        }, RoutingStrategies.Tunnel);
        // Avalonia: sarlavha ro'yxati to'lganda (sahifa allaqachon ko'rinib turganida) o'lchami yangilanadi, lekin joylashuvi
        // (arrange) ba'zan o'tkazib yuboriladi — kenglik 0 qolib, 1..31 kun sarlavhasi ko'rinmaydi. Shu holatni tuzatamiz.
        LayoutUpdated += (_, _) =>
        {
            if (HeaderList.Bounds.Width + 1 < HeaderList.DesiredSize.Width)
                HeaderRow.InvalidateArrange();
        };
    }

    private void OnCellTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is AttendancePageViewModel vm && (sender as Control)?.DataContext is AttendanceCellV2 cell)
            vm.SelectCell(cell);
    }

    /// <summary>5.10: Dam / Boshqa vaqt (H2), Sababli (H8), istisnoni olib tashlash — faqat «Jadval bo'yicha» xodimlar; izoh majburiy.</summary>
    private void OnCellContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not AttendancePageViewModel vm || sender is not Control control || control.DataContext is not AttendanceCellV2 cell)
            return;
        vm.SelectCell(cell);
        e.Handled = true;
        if (BuildMenu(vm, cell) is { } menu)
            menu.Open(control);
    }

    /// <summary>Menyu bandlari (testlar ham shu yerdan oladi); Rahbar — menyu yo'q.</summary>
    public static ContextMenu? BuildMenu(AttendancePageViewModel vm, AttendanceCellV2 cell)
    {
        if (!vm.CanEdit)
            return null;
        MenuItem Item(string header, Func<Task> action)
        {
            var item = new MenuItem { Header = header };
            item.Click += async (_, _) => await action();
            return item;
        }
        var menu = new ContextMenu();
        if (!cell.IsSchedule)
        {
            menu.Items.Add(new MenuItem { Header = Strings.ScheduleOnlyHint, IsEnabled = false });
            return menu;
        }
        menu.Items.Add(Item(Strings.MenuDayOff, () => vm.SetDayOffAsync(cell)));
        menu.Items.Add(Item(Strings.MenuOtherTime, () => vm.SetOtherTimeAsync(cell)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Strings.MenuExcusedPaid, () => vm.SetExcusedAsync(cell, paid: true)));
        menu.Items.Add(Item(Strings.MenuExcusedUnpaid, () => vm.SetExcusedAsync(cell, paid: false)));
        if (cell.Day.HasOverride) // kunda istisno bo'lsagina — aks holda server «istisno yo'q» deydi
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(Strings.MenuRemoveOverride, () => vm.ClearDayAsync(cell)));
        }
        return menu;
    }

    private void OnPendingTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is PendingItemV2 item)
            item.ShowCommand.Execute(null);
    }
}
