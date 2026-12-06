using System.Runtime.InteropServices;
using Avalonia.Headless.XUnit;
using Avalonia.Platform;
using Oylik.Desktop.Views;

namespace Oylik.Desktop.Tests;

/// <summary>
/// Logo: (1) exe faylida Win32 ikona resursi (Explorer, ish stoli yorlig'i, vazifalar paneli) — csproj ApplicationIcon;
/// (2) oyna ikonasi — avares://Oylik/Assets/oylik.ico yuklanadi va MainWindow/dialoglarga qo'yiladi.
/// </summary>
public sealed class AppIconTests
{
    [AvaloniaFact]
    public void Icon_asset_loads_and_main_window_gets_it()
    {
        using (var stream = AssetLoader.Open(new Uri("avares://Oylik/Assets/oylik.ico")))
            stream.Length.Should().BeGreaterThan(50_000, "9 o'lchamli .ico (16–256 px)");
        AppIcon.Get().Should().NotBeNull();

        new V2.ShellWindow().Icon.Should().NotBeNull("sarlavha va vazifalar panelidagi ikona");
        new V2.SetupWindow().Icon.Should().NotBeNull("birinchi ekran");
        new DialogWindow().Icon.Should().NotBeNull();
    }

    [Fact]
    public void Built_exe_embeds_the_win32_icon()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // Test chiqishiga Oylik.exe (apphost) ham ko'chiriladi — publish ham shu resursni single-file exe'ga oladi.
        var exe = Path.Combine(AppContext.BaseDirectory, "Oylik.exe");
        File.Exists(exe).Should().BeTrue();
        CountResources(exe, RtGroupIcon).Should().Be(1, "bitta ikona guruhi (ApplicationIcon)");
        CountResources(exe, RtIcon).Should().Be(9, "oylik.ico dagi 9 o'lcham");
    }

    [Fact]
    public void Taskbar_icon_big_comes_from_the_exe_at_system_size()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var exe = Path.Combine(AppContext.BaseDirectory, "Oylik.exe");
        var module = LoadLibraryEx(exe, IntPtr.Zero, LoadLibraryAsDatafile | LoadLibraryAsImageResource);
        module.Should().NotBe(IntPtr.Zero);
        // Haqiqiy Win32 oyna (headless Avalonia'da HWND yo'q) — ilova MainWindow'ga qiladigan amalning o'zi
        var hwnd = CreateWindowEx(0, "STATIC", "Oylik icon test", 0, 0, 0, 100, 100, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        hwnd.Should().NotBe(IntPtr.Zero);
        try
        {
            var applied = NativeWindowIcon.Apply(hwnd, module);
            applied.Should().NotBe(IntPtr.Zero, "exe'da #32512 ikona guruhi bor");

            var big = SendMessage(hwnd, 0x007F /* WM_GETICON */, 1 /* ICON_BIG */, IntPtr.Zero);
            big.Should().Be(applied);
            var dpi = GetDpiForWindow(hwnd);
            var expected = GetSystemMetricsForDpi(11 /* SM_CXICON */, dpi == 0 ? 96 : dpi);
            IconSize(big).Should().Be((expected, expected), "taskbar uchun tizim o'lchami (96 dpi — 32 px), 24 px emas");
            GetClassLongPtr(hwnd, -14 /* GCLP_HICON */).Should().Be(applied, "klass ikonasi ham (Explorer zaxirasi)");

            // Avalonia WM_GETICON'ga o'zi (24 px) javob beradi — hook ICON_BIG so'rovini exe ikonasi bilan qaytaradi,
            // taskbar so'ragan DPI'da (lParam): 96 dpi → 32 px, 144 dpi (150%) → 48 px; ICON_SMALL'ga tegmaydi.
            var forTaskbar = NativeWindowIcon.HandleMessage(hwnd, 0x007F, 1, IntPtr.Zero, module);
            forTaskbar.Should().Be(applied);
            IconSize(NativeWindowIcon.HandleMessage(hwnd, 0x007F, 1, 144, module)!.Value).Should().Be((48, 48));
            NativeWindowIcon.HandleMessage(hwnd, 0x007F, 0 /* ICON_SMALL */, IntPtr.Zero, module).Should().BeNull();
            NativeWindowIcon.HandleMessage(hwnd, 0x007F, 1, IntPtr.Zero, IntPtr.Zero).Should().BeNull("resurs yo'q — Avalonia'niki qoladi");
        }
        finally
        {
            DestroyWindow(hwnd);
            FreeLibrary(module);
        }
    }

    private static (int, int) IconSize(IntPtr icon)
    {
        GetIconInfo(icon, out var info).Should().BeTrue();
        try
        {
            GetObject(info.hbmColor, Marshal.SizeOf<BITMAP>(), out var bmp).Should().BeGreaterThan(0);
            return (bmp.bmWidth, bmp.bmHeight);
        }
        finally
        {
            DeleteObject(info.hbmColor);
            DeleteObject(info.hbmMask);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP { public int bmType; public int bmWidth; public int bmHeight; public int bmWidthBytes; public ushort bmPlanes; public ushort bmBitsPixel; public IntPtr bmBits; }

    [DllImport("user32", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string title, int style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, nint wParam, IntPtr lParam);

    [DllImport("user32", EntryPoint = "GetClassLongPtrW")]
    private static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);

    [DllImport("user32")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32")]
    private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);

    [DllImport("gdi32", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr obj, int size, out BITMAP bmp);

    [DllImport("gdi32")]
    private static extern bool DeleteObject(IntPtr obj);

    private const int RtIcon = 3;
    private const int RtGroupIcon = 14;

    private static int CountResources(string file, int type)
    {
        var module = LoadLibraryEx(file, IntPtr.Zero, LoadLibraryAsDatafile | LoadLibraryAsImageResource);
        if (module == IntPtr.Zero)
            throw new InvalidOperationException($"{file} ochilmadi: {Marshal.GetLastWin32Error()}");
        try
        {
            var count = 0;
            EnumResourceNames(module, type, (_, _, _, _) => { count++; return true; }, IntPtr.Zero);
            return count;
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    private const uint LoadLibraryAsDatafile = 0x2;
    private const uint LoadLibraryAsImageResource = 0x20;

    private delegate bool EnumResNameProc(IntPtr module, IntPtr type, IntPtr name, IntPtr param);

    [DllImport("kernel32", EntryPoint = "LoadLibraryExW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

    [DllImport("kernel32")]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("kernel32", EntryPoint = "EnumResourceNamesW")]
    private static extern bool EnumResourceNames(IntPtr module, nint type, EnumResNameProc callback, IntPtr param);
}
