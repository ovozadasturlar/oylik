using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;

[assembly: AvaloniaTestApplication(typeof(Oylik.Desktop.Tests.TestAppBuilder))]

namespace Oylik.Desktop.Tests;

/// <summary>
/// Headless Avalonia: haqiqiy uslublar (Semi + DataGrid Semi + AppStyles), App.axaml.cs ishlatilmaydi.
/// B2.8b: avval PayrollEditingTests.cs ichida edi — o'sha fayl bilan birga ketib, DataGrid/ToggleSwitch shablonsiz qolgan edi;
/// endi alohida faylda (eski qobiq testlariga bog'liq emas).
/// </summary>
public sealed class TestApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new Semi.Avalonia.SemiTheme());
        Styles.Add(new Semi.Avalonia.DataGrid.DataGridSemiTheme());
        Styles.Add(new StyleInclude(new Uri("avares://Oylik/")) { Source = new Uri("avares://Oylik/Styles/AppStyles.axaml") });
    }
}

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<TestApp>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true });
}
