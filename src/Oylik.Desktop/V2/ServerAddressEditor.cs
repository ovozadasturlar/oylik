using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Desktop.Resources;

namespace Oylik.Desktop.V2;

/// <summary>
/// B4 (3d): server manzilini topish va o'zgartirish — «Server yo'q» qatlami (kirishsiz: DHCP IP'ni almashtirsa boshqa yo'l yo'q;
/// Sozlamalardagi tahrir — keyingi relizda). «Mahalliy tarmoqdan qidirish» — server ID bo'yicha; «Manzilni o'zgartirish» — lokal +
/// global, saqlashdan oldin tekshiruv: bittasi tirik va SHU server (kalit shu serverniki). O'zgarsa <see cref="Changed"/> — qobiq
/// darhol qayta ulanadi.
/// </summary>
public sealed partial class ServerAddressEditor(IOylikApi api) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClosed))]
    private bool _isEditing;

    public bool IsClosed => !IsEditing;

    [ObservableProperty] private string _localUrl = "";
    [ObservableProperty] private string _globalUrl = "";

    /// <summary>Xato (qizil).</summary>
    [ObservableProperty] private string? _message;

    /// <summary>Holat yoki natija (qidirilmoqda, topildi, saqlandi).</summary>
    [ObservableProperty] private string? _result;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(SaveCommand), nameof(FindCommand))]
    private bool _isBusy;

    /// <summary>Manzil o'zgardi (qo'lda yoki qidiruvda topildi) va saqlandi.</summary>
    public event Action? Changed;

    private bool CanRun => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void Edit()
    {
        LocalUrl = api.Settings?.LocalUrl ?? "";
        GlobalUrl = api.Settings?.GlobalUrl ?? "";
        Message = null;
        Result = null;
        IsEditing = true;
    }

    [RelayCommand]
    private void Cancel()
    {
        IsEditing = false;
        Message = null;
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task SaveAsync()
    {
        IsBusy = true;
        Message = null;
        Result = null;
        try
        {
            var check = await api.ChangeAddressesAsync(LocalUrl, GlobalUrl);
            if (!check.Ok)
            {
                Message = ServerAddressTexts.Problem(check);
                return;
            }
            IsEditing = false;
            Result = Strings.ServerAddressSaved;
            Changed?.Invoke();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task FindAsync()
    {
        IsBusy = true;
        Message = null;
        Result = Strings.ServerSearchingLan;
        try
        {
            if (await api.FindServerOnLanAsync())
            {
                Result = Strings.ServerFoundOnLan(api.Settings?.LocalUrl ?? "");
                IsEditing = false;
                Changed?.Invoke();
            }
            else
            {
                Result = null;
                Message = Strings.ServerNotFoundOnLan;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }
}
