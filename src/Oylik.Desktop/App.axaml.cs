using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Oylik.Core.Domain;

namespace Oylik.Desktop;

/// <summary>
/// B2.8: faqat v2 (server-markaziy) qobiq. <c>server.json</c> bor — kirish oynasi (<see cref="StartV2"/>); yo'q — birinchi ekran
/// (<see cref="StartSetup"/>; eski lokal baza qolgan bo'lsa — ogohlantirish bilan, ulangach zaxiraga ko'chiriladi).
/// </summary>
public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var home = Client.ClientHome.Default;
            if (home.IsV2)
                StartV2(desktop, home);
            else
                StartSetup(desktop, home);
        }
        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyTheme(UiTheme theme) => RequestedThemeVariant = theme switch
    {
        UiTheme.Dark => ThemeVariant.Dark,
        UiTheme.System => ThemeVariant.Default,
        _ => ThemeVariant.Light,
    };

    private static UiTheme? ParseTheme(string? value) => value?.ToLowerInvariant() switch
    {
        "dark" => UiTheme.Dark,
        "light" => UiTheme.Light,
        "system" => UiTheme.System,
        _ => null,
    };

    private static string? ArgValue(string[]? args, string name)
    {
        if (args is null) return null;
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>
    /// Dasturchi uchun: <c>--snapshot &lt;papka&gt; [--lang uz-Latn|uz-Cyrl|ru] [--theme light|dark]</c> — ekranlarni PNG ga chizadi
    /// va chiqadi. server.json yo'q — o'rnatish ekrani (<c>--server &lt;url&gt;</c> bilan «Tekshirish» natijasi); bor — kirish va
    /// ish ekranlari (<c>--login &lt;login&gt;</c>, parol <c>OYLIK_SNAPSHOT_PASSWORD</c> da). Ma'lumotli snapshot —
    /// <c>tools/Oylik.DemoServer</c> (in-process server, sintetik ma'lumot); eski <c>--seed</c>/<c>--switch-*</c> →
    /// <see cref="DesktopArgs.Retired"/>.
    /// </summary>
    private static string? SnapshotArgs(string[]? args) => ArgValue(args, "--snapshot");

    public static void Render(Control control, string path)
    {
        var size = new PixelSize((int)control.Bounds.Width, (int)control.Bounds.Height);
        using var bitmap = new RenderTargetBitmap(size);
        bitmap.Render(control);
        bitmap.Save(path);
    }
}
