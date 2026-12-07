using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.ViewModels;

namespace Oylik.Desktop.V2;

/// <summary>Rol tanlovi (ComboBox) — nomi joriy tilda.</summary>
public sealed record RoleOption(UserRole Role)
{
    public override string ToString() => Strings.RoleNameV2(Role);
}

/// <summary>B2.5: yangi hisob — login, ism, rol, parol/PIN (server tekshiradi: login band, parol uzunligi).</summary>
public sealed partial class V2NewUserViewModel(IOylikApi api) : DialogViewModel
{
    public IReadOnlyList<RoleOption> Roles { get; } = Enum.GetValues<UserRole>().Select(r => new RoleOption(r)).ToList();

    [ObservableProperty] private string _login = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private RoleOption? _role;
    [ObservableProperty] private string? _error;

    public UserDto? Created { get; private set; }

    [RelayCommand]
    private void Cancel() => Close();

    [RelayCommand]
    public async Task SaveAsync()
    {
        Error = null;
        if (string.IsNullOrWhiteSpace(Login) || string.IsNullOrWhiteSpace(Name) || Role is null)
        {
            Error = Strings.V2LoginEmpty;
            return;
        }
        if (Password.Length < ApiV2.MinPasswordLength)
        {
            Error = Strings.PasswordTooShort; // B4 (1i): server ham tekshiradi
            return;
        }
        try
        {
            Created = await api.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest(Login.Trim(), Name.Trim(), Role.Role, Password));
            Close();
        }
        catch (ServerUnavailableException)
        {
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
        }
    }
}
