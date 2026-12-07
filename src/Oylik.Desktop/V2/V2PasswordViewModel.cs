using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.ViewModels;

namespace Oylik.Desktop.V2;

/// <summary>
/// B4 (1i): parol almashtirish oynasi. O'z hisobi — joriy parol majburiy (server ham tekshiradi, Admin uchun ham: ochiq qolgan
/// sessiyadan parolni egallab bo'lmasin). Boshqa hisob (Admin) — joriy parolsiz. Yangi parol kamida <see cref="ApiV2.MinPasswordLength"/>
/// belgi va takrori bilan (yashirin maydonda xato terilsa, hisob egasi kira olmay qolmasin).
/// </summary>
public sealed partial class V2PasswordViewModel(IOylikApi api, UserDto user, bool self) : DialogViewModel
{
    public bool IsSelf { get; } = self;
    public string Login { get; } = user.Login;
    public string Hint { get; } = self ? Strings.OwnPasswordPrompt : Strings.PasswordPrompt(user.Login);

    [ObservableProperty] private string _currentPassword = "";
    [ObservableProperty] private string _newPassword = "";
    [ObservableProperty] private string _repeatPassword = "";
    [ObservableProperty] private string? _error;

    /// <summary>Server parolni o'zgartirdi.</summary>
    public bool Changed { get; private set; }

    [RelayCommand]
    private void Cancel() => Close();

    [RelayCommand]
    public async Task SaveAsync()
    {
        Error = Validate();
        if (Error is not null)
            return;
        try
        {
            await api.PostAsync(ApiV2.Routes.UserPassword(user.Id), new SetPasswordRequest(NewPassword, IsSelf ? CurrentPassword : null));
            Changed = true;
            Close();
        }
        catch (ServerUnavailableException)
        {
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.InvalidCredentials)
        {
            CurrentPassword = "";
            Error = Strings.CurrentPasswordWrong;
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
        }
    }

    private string? Validate()
    {
        if (IsSelf && CurrentPassword.Length == 0)
            return Strings.CurrentPasswordRequired;
        if (NewPassword.Length < ApiV2.MinPasswordLength)
            return Strings.PasswordTooShort;
        return NewPassword == RepeatPassword ? null : Strings.PasswordsDiffer;
    }
}
