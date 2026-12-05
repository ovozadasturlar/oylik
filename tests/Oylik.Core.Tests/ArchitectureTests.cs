using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;

namespace Oylik.Core.Tests;

/// <summary>
/// Qatlamlar chegarasi (reja-server-markaz.md, Bosqich 7–8): yig'ilgan assembly'larning metadata'si o'qiladi (yuklanmaydi) —
/// qaysi tashqi turlarga murojaat (TypeRef jadvali: imzo, maydon, metod tanasi, generic argument — hammasi) va qanday satr
/// literallari (UserString) bor.
/// Assembly'lar shu test loyihasi bilan bir xil konfiguratsiyada yig'iladi (csproj: ReferenceOutputAssembly=false).
/// </summary>
public sealed class ArchitectureTests
{
    private static string Repo([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    /// <summary>Test bilan bir xil konfiguratsiya: …/bin/{Debug|Release}/net10.0/.</summary>
    private static string Configuration =>
        new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Parent!.Name;

    private static string AssemblyPath(string project, string assembly)
    {
        var path = Path.Combine(Repo(), "src", project, "bin", Configuration, "net10.0", assembly + ".dll");
        File.Exists(path).Should().BeTrue($"{path} yig'ilgan bo'lishi kerak (dotnet build Oylik.sln)");
        return path;
    }

    private static string Desktop => AssemblyPath("Oylik.Desktop", "Oylik");
    private static string Agent => AssemblyPath("Oylik.Agent", "Oylik.Agent");
    private static string Server => AssemblyPath("Oylik.Server", "Oylik.Server");

    /// <summary>Assembly murojaat qiladigan tashqi turlar: (assembly, to'liq nom). Ichki (nested) turlar — tashqi tur nomi bilan.</summary>
    private static List<(string Assembly, string Type)> TypeReferences(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var result = new List<(string, string)>();
        foreach (var handle in md.TypeReferences)
        {
            var type = md.GetTypeReference(handle);
            var scope = type.ResolutionScope;
            var ns = md.GetString(type.Namespace);
            var name = md.GetString(type.Name);
            while (scope.Kind == HandleKind.TypeReference) // nested: tashqi turgacha
            {
                var outer = md.GetTypeReference((TypeReferenceHandle)scope);
                ns = md.GetString(outer.Namespace);
                name = md.GetString(outer.Name) + "+" + name;
                scope = outer.ResolutionScope;
            }
            var assembly = scope.Kind == HandleKind.AssemblyReference
                ? md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)scope).Name)
                : "";
            result.Add((assembly, ns.Length > 0 ? ns + "." + name : name));
        }
        return result;
    }

    private static List<string> UserStrings(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var result = new List<string>();
        var handle = MetadataTokens.UserStringHandle(1);
        while (!handle.IsNil)
        {
            result.Add(md.GetUserString(handle));
            handle = md.GetNextHandle(handle);
        }
        return result;
    }

    private static bool InNamespace(string type, string ns) => type.StartsWith(ns + ".", StringComparison.Ordinal);

    /// <summary>
    /// TODO (oy-agent bilan kelishib): agent tray matnlari (Strings.cs «Agent» bloki: AgentTerminalLine/AgentServerLine/
    /// AgentRealtimeLine/SyncIndicatorOf) Agent loyihasiga ko'chgach — ro'yxat bo'shaydi.
    /// </summary>
    private static readonly string[] DesktopAgentExceptions = ["Oylik.Data.Agent.AgentStatus"];

    [Fact]
    public void Desktop_does_not_use_agent_or_terminal_types()
    {
        var forbidden = TypeReferences(Desktop)
            .Where(t => t.Assembly == "Oylik.Data" && (InNamespace(t.Type, "Oylik.Data.Agent") || InNamespace(t.Type, "Oylik.Data.Terminal")))
            .Select(t => t.Type)
            .Distinct()
            .ToList();
        forbidden.Except(DesktopAgentExceptions).Should().BeEmpty(
            "desktop terminal/agent ichki turlarini ishlatmaydi — terminal bilan faqat agent ishlaydi, desktop serverdan o'qiydi");
    }

    /// <summary>Ruxsat etilgan istisno faqat Strings.cs (Agent loyihasi ham kompilyatsiya qiladi) — boshqa desktop fayllarida yo'q.</summary>
    [Fact]
    public void Only_the_shared_strings_file_mentions_agent_types_in_desktop_sources()
    {
        var root = Path.Combine(Repo(), "src", "Oylik.Desktop");
        var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".axaml", StringComparison.Ordinal))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => File.ReadAllText(f) is var text && (text.Contains("Oylik.Data.Agent") || text.Contains("Oylik.Data.Terminal")))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .ToList();
        files.Should().BeSubsetOf(["Resources/Strings.cs"]);
    }

    [Fact]
    public void Agent_does_not_use_the_desktop_database_or_payroll_service()
    {
        var used = TypeReferences(Agent)
            .Where(t => t.Assembly == "Oylik.Data" && t.Type is "Oylik.Data.OylikDbContext" or "Oylik.Data.PayrollService"
                        || t.Type.StartsWith("Oylik.Data.PayrollService+", StringComparison.Ordinal))
            .Select(t => t.Type)
            .Distinct()
            .ToList();
        used.Should().BeEmpty("agent o'z agent.db si bilan ishlaydi — desktop bazasi va oylik xizmati agentda yo'q");
    }

    [Fact]
    public void Server_does_not_reference_the_desktop_data_layer()
    {
        TypeReferences(Server).Select(t => t.Assembly).Distinct()
            .Should().NotContain(["Oylik.Data", "Oylik", "Oylik.Agent"], "server faqat Contracts (+ Core) bilan ishlaydi");
    }

    /// <summary>
    /// Server terminal/voqea Id formulalarini (<c>MD5("hik-terminal:{seriya}")</c>, <c>hik-event:…</c>) bilmasligi kerak —
    /// Id'larni agent o'zi beradi.
    /// </summary>
    [Fact(Skip = "TODO: TerminalDevices.IdOf (src/Oylik.Server/TerminalDevices.cs:24) — agent holat xabarida DeviceId'ni o'zi yuboradigan bo'lgach olib tashlanadi, keyin Skip olinadi")]
    public void Server_does_not_know_terminal_id_formulas()
    {
        UserStrings(Server).Where(s => s.Contains("hik-terminal:", StringComparison.Ordinal) || s.Contains("hik-event:", StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    /// <summary>Skip'dagi tekshiruv ishlaydi: hozir server satrlarida formula bor (TODO olib tashlanganda bu test o'chiriladi).</summary>
    [Fact]
    public void Terminal_id_formula_check_sees_the_current_server_literal()
    {
        UserStrings(Server).Should().Contain(s => s.Contains("hik-terminal:", StringComparison.Ordinal),
            "UserString o'qish ishlaydi; TerminalDevices.IdOf olib tashlangach bu test va Skip olinadi");
    }
}
