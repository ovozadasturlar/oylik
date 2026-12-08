using System.Security.Cryptography;
using System.Text;

namespace Oylik.Data.Agent;

/// <summary>
/// Bosqich 2: terminalni faqat BITTA jarayon so'raydi. Fon agenti ishlayotganda nomli mutex ushlab turadi; desktop har
/// tick oldidan tekshiradi — mutex bor bo'lsa terminalni o'zi so'ramaydi (agent birlamchi), yo'q bo'lsa hozirgidek so'raydi.
/// Mutex nomi baza yo'liga bog'langan: boshqa OYLIK_HOME (sinov, demo) haqiqiy o'rnatmani to'smaydi.
/// Mutex egalik uchun emas, "jarayon tirikmi" belgisi sifatida ishlatiladi: jarayon tugasa (hatto yiqilsa) OS uni yo'qotadi.
/// </summary>
public sealed class AgentLock : IDisposable
{
    private readonly Mutex _mutex;

    private AgentLock(Mutex mutex, string name)
    {
        _mutex = mutex;
        Name = name;
    }

    /// <summary>Ushlab turilgan mutex nomi (log uchun).</summary>
    public string Name { get; }

    /// <summary>Baza yo'li bo'yicha nom asosi (prefikssiz): <c>Oylik.TerminalPoller.{xesh}</c>.</summary>
    public static string BaseName(AppPaths paths)
    {
        var full = Path.GetFullPath(paths.Database).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16];
        return $"Oylik.TerminalPoller.{hash}";
    }

    /// <summary>Avval <c>Global\</c> (service — session 0 va foydalanuvchi sessiyasi bir-birini ko'radi), ruxsat bo'lmasa <c>Local\</c>.</summary>
    private static IEnumerable<string> Names(string baseName)
    {
        yield return @"Global\" + baseName;
        yield return @"Local\" + baseName;
    }

    /// <summary>Agent uchun: mutexni yaratadi. Boshqa agent allaqachon ishlayotgan bo'lsa — null.</summary>
    public static AgentLock? TryAcquire(AppPaths paths) => TryAcquireNamed(BaseName(paths));

    /// <summary>Nom asosi bo'yicha (prefikssiz): avval <c>Global\</c>, ruxsat bo'lmasa <c>Local\</c>. Boshqa jarayon ushlab tursa — null.</summary>
    internal static AgentLock? TryAcquireNamed(string baseName)
    {
        foreach (var name in Names(baseName))
        {
            Mutex mutex;
            bool createdNew;
            try
            {
                mutex = new Mutex(initiallyOwned: false, name, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                // Global nomda yaratishga ruxsat yo'q yoki boshqa foydalanuvchining agenti ushlab turibdi
                if (IsHeldBy(name))
                    return null;
                continue;
            }
            if (!createdNew)
            {
                mutex.Dispose();
                return null; // boshqa agent ishlayapti
            }
            return new AgentLock(mutex, name);
        }
        return null;
    }

    /// <summary>Desktop uchun: shu bazaning agenti ishlayaptimi.</summary>
    public static bool IsHeld(AppPaths paths) => IsHeldNamed(BaseName(paths));

    internal static bool IsHeldNamed(string baseName) => Names(baseName).Any(IsHeldBy);

    private static bool IsHeldBy(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var existing))
                return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // bor, lekin boshqa hisob (masalan, service) yaratgan
        }
    }

    public void Dispose() => _mutex.Dispose();
}

/// <summary>Yagona nusxa qulflari — <see cref="MachineLocks"/> (haqiqiy nomli mutex) yoki testdagi soxta.</summary>
public interface IInstanceLocks
{
    /// <summary>Qulfni oladi (jarayon tugaguncha yoki Dispose'gacha); boshqa jarayon ushlab tursa — null.</summary>
    IDisposable? TryAcquire(string name);

    /// <summary>Boshqa jarayon (yoki shu jarayon) ushlab turibdimi.</summary>
    bool IsHeld(string name);
}

/// <summary>
/// 0.3.4 A1: bitta kompyuterda bitta agent. Qulflar kompyuter bo'yicha — nomi <c>--home</c>/<c>OYLIK_HOME</c> ga bog'liq EMAS
/// (<see cref="AgentLock"/> esa baza yo'liga bog'liq edi: boshqa papka bilan ikkinchi agent ham ishlab ketardi). <c>Global\</c> nomda —
/// xizmat (session 0) va foydalanuvchi sessiyasidagi tray bir-birini ko'radi. <see cref="Engine"/> — dvigatel (terminal ↔ server):
/// birlashgan rejim, <c>--no-tray</c>, xizmat; <see cref="Tray"/> — tray UI (birlashgan rejim yoki xizmatning <c>--tray</c> jarayoni).
/// </summary>
/// <param name="prefix">Testlar uchun: boshqa nom maydoni (haqiqiy agent bilan to'qnashmasin); odatda bo'sh.</param>
public sealed class MachineLocks(string prefix = "") : IInstanceLocks
{
    public const string Engine = "Oylik.Agent.Engine";
    public const string Tray = "Oylik.Agent.Tray";

    public static readonly MachineLocks Instance = new();

    public IDisposable? TryAcquire(string name) => AgentLock.TryAcquireNamed(prefix + name);

    public bool IsHeld(string name) => AgentLock.IsHeldNamed(prefix + name);
}
