using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using Oylik.Data;
using Oylik.Legacy;
using Oylik.Legacy.Export;
using Oylik.Legacy.Sync;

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
    private static string Client => AssemblyPath("Oylik.Client", "Oylik.Client");

    private static List<string> ReferencedAssemblies(string path) => TypeReferences(path).Select(t => t.Assembly).Distinct().ToList();

    private static bool IsDatabaseOrUi(string assembly) =>
        assembly.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
        || assembly.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal)
        || assembly.StartsWith("Npgsql", StringComparison.Ordinal)
        || assembly.StartsWith("Avalonia", StringComparison.Ordinal);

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

    /// <summary>Bosqich 8 §6a: agent matnlari Agent loyihasiga (AgentStrings.cs) ko'chdi — desktop'da istisno yo'q.</summary>
    private static readonly string[] DesktopAgentExceptions = [];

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
            .Where(t => t.Assembly == "Oylik.Legacy" || t.Type.Contains("OylikDbContext", StringComparison.Ordinal)
                        || t.Type.Contains("PayrollService", StringComparison.Ordinal))
            .Select(t => t.Type)
            .Distinct()
            .ToList();
        used.Should().BeEmpty("agent o'z agent.db si bilan ishlaydi — desktop bazasi va oylik xizmati agentda yo'q");
    }

    // ---------- B2.8c: eski desktop steki — faqat Oylik.Legacy (publish qilinmaydi) ----------

    /// <summary>Eski stek turlari Oylik.Legacy'da; Oylik.Data'da (agent tashiydi) ular ham, ClosedXML ham yo'q.</summary>
    [Fact]
    public void Legacy_stack_lives_only_in_Oylik_Legacy()
    {
        Type[] legacy = [typeof(PayrollService), typeof(OylikDbContext), typeof(ServerSync), typeof(BackupService), typeof(UiPreferences),
            typeof(ExcelImporter), typeof(ExcelExporter), typeof(LegacyExporter)];
        legacy.Select(t => t.Assembly.GetName().Name).Distinct().Should().Equal("Oylik.Legacy");
        typeof(OylikDbContext).Assembly.GetTypes().Where(t => t.Namespace == "Oylik.Legacy.Migrations").Should().HaveCountGreaterThan(10,
            "eski migratsiyalar (ID'lar o'zgarmagan) — LegacyExport mavjud oylik.db'ni o'qiydi");

        var data = typeof(AppPaths).Assembly;
        data.GetName().Name.Should().Be("Oylik.Data");
        data.GetTypes().Select(t => t.Name)
            .Where(n => n.Contains("PayrollService", StringComparison.Ordinal) || n is "OylikDbContext" or "ServerSync" or "BackupService"
                        or "UiPreferences" or "ExcelImporter" or "ExcelExporter" or "LegacyExporter")
            .Should().BeEmpty("Data'da faqat agentga keraklisi qoladi");
        data.GetTypes().Where(t => t.Namespace is { } ns && ns.Contains("Migrations", StringComparison.Ordinal)).Should().BeEmpty();
        data.GetReferencedAssemblies().Select(a => a.Name).Should().NotContain("ClosedXML");
    }

    /// <summary>Publish qilinadigan loyihalar (Desktop, Agent, Server, Client) Oylik.Legacy'ga bog'lanmaydi — IL, deps.json va csproj.</summary>
    [Fact]
    public void Shipped_projects_never_reference_Oylik_Legacy()
    {
        foreach (var (project, assembly) in new[] { (Desktop, "Oylik"), (Agent, "Oylik.Agent"), (Server, "Oylik.Server"), (Client, "Oylik.Client") })
        {
            ReferencedAssemblies(project).Should().NotContain("Oylik.Legacy", assembly);
            var deps = Path.ChangeExtension(project, ".deps.json");
            File.Exists(deps).Should().BeTrue(deps);
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(deps));
            var libraries = json.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name.Split('/')[0]).ToList();
            libraries.Should().Contain(assembly, "tekshiruv haqiqiy deps faylini o'qiyapti");
            libraries.Should().NotContain("Oylik.Legacy", $"{assembly}.deps.json: eski stek publish'ga kirmaydi");
        }
        // Agent Excel bilan ishlamaydi — ClosedXML faqat eski stek bilan kelardi (Desktop'da Client.Excel uchun bor)
        using (var agentDeps = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(Agent, ".deps.json"))))
            agentDeps.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name.Split('/')[0])
                .Should().NotContain("ClosedXML", "agent publish'ida eski Excel/oylik steki yo'q");
        foreach (var name in new[] { "Oylik.Desktop", "Oylik.Agent", "Oylik.Server", "Oylik.Client", "Oylik.Data", "Oylik.Core", "Oylik.Contracts" })
        {
            File.ReadAllText(Path.Combine(Repo(), "src", name, name + ".csproj")).Should().NotContain("Oylik.Legacy", name);
        }
    }

    // ---------- B2: yupqa klient chegaralari ----------

    [Fact]
    public void Client_layer_has_no_database_ui_or_server()
    {
        var refs = ReferencedAssemblies(Client);
        refs.Should().NotContain(["Oylik.Data", "Oylik.Server", "Oylik", "Oylik.Agent"], "klient faqat Contracts + Core ustida");
        refs.Where(IsDatabaseOrUi).Should().BeEmpty("klientda baza (EF/SQLite/PG) va UI yo'q");
    }

    private static bool IsLocalDatabase(string name) =>
        name is "Oylik.Data" or "Oylik.Legacy" || name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
        || name.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal) || name.StartsWith("SQLitePCLRaw", StringComparison.Ordinal)
        || name.StartsWith("Npgsql", StringComparison.Ordinal);

    [Fact]
    public void Desktop_never_links_the_server_or_ef_directly()
    {
        var refs = ReferencedAssemblies(Desktop);
        refs.Should().NotContain("Oylik.Server", "server desktopga faqat testlarda (in-process) ulanadi");
        refs.Where(IsLocalDatabase).Should().BeEmpty("B2.8: desktop yupqa klient — lokal baza qatlami, EF, SQLite yo'q");
    }

    /// <summary>
    /// B2.8: tranzitiv ham — Oylik.deps.json (publish shundan yig'iladi) da Oylik.Data/EF/SQLite yo'q, csproj'da ham.
    /// </summary>
    [Fact]
    public void Desktop_build_and_project_have_no_local_database_dependencies()
    {
        var deps = Path.ChangeExtension(Desktop, ".deps.json");
        File.Exists(deps).Should().BeTrue(deps);
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(deps));
        var libraries = json.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name.Split('/')[0]).ToList();
        libraries.Should().Contain("Oylik.Client", "tekshiruv haqiqiy deps faylini o'qiyapti");
        libraries.Where(IsLocalDatabase).Should().BeEmpty();

        var csproj = File.ReadAllText(Path.Combine(Repo(), "src", "Oylik.Desktop", "Oylik.Desktop.csproj"));
        csproj.Should().NotContain("Oylik.Data.csproj").And.NotContain("EntityFrameworkCore").And.NotContain("Sqlite");
    }

    [Fact]
    public void Agent_does_not_use_the_desktop_client()
    {
        ReferencedAssemblies(Agent).Should().NotContain("Oylik.Client", "agent o'z HttpAgentServer'i bilan ishlaydi");
    }

    /// <summary>B2.8: butun Desktop manbasi lokal bazaga tegmaydi: Oylik.Data, PayrollService, AppPaths, OylikDbContext so'zlari yo'q.</summary>
    [Fact]
    public void Desktop_sources_do_not_touch_the_local_database()
    {
        var root = Path.Combine(Repo(), "src", "Oylik.Desktop");
        var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".axaml", StringComparison.Ordinal))
            .ToList();
        files.Should().HaveCountGreaterThan(40);
        files.Should().Contain(f => f.EndsWith("App.axaml.cs", StringComparison.Ordinal));
        files.Where(f => File.ReadAllText(f) is var text
                         && (text.Contains("Oylik.Data", StringComparison.Ordinal) || System.Text.RegularExpressions.Regex.IsMatch(text, @"Oylik\.Legacy\b")
                             || text.Contains("PayrollService", StringComparison.Ordinal)
                             || text.Contains("AppPaths", StringComparison.Ordinal) || text.Contains("OylikDbContext", StringComparison.Ordinal)))
            .Select(f => Path.GetRelativePath(root, f))
            .Should().BeEmpty();
    }

    [Fact]
    public void Server_does_not_reference_the_desktop_data_layer()
    {
        TypeReferences(Server).Select(t => t.Assembly).Distinct()
            .Should().NotContain(["Oylik.Data", "Oylik.Legacy", "Oylik", "Oylik.Agent"], "server faqat Contracts (+ Core) bilan ishlaydi");
    }

    /// <summary>
    /// B4: server tasviri (Dockerfile) Server'ning barcha loyiha bog'lanishlarini (tranzitiv) va Directory.Build.props'ni (versiya)
    /// ko'chiradi — B1 da Core qo'shilganda Dockerfile yangilanmagan, `docker build` kompilyatsiyada yiqilardi.
    /// </summary>
    [Fact]
    public void Server_docker_image_copies_every_project_the_server_builds_from()
    {
        var repo = Repo();
        var projects = new SortedSet<string>(StringComparer.Ordinal);
        void Walk(string name)
        {
            if (!projects.Add(name))
                return;
            var csproj = File.ReadAllText(Path.Combine(repo, "src", name, name + ".csproj"));
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(csproj, @"ProjectReference Include=""\.\.[\\/]([\w.]+)[\\/]"))
                Walk(m.Groups[1].Value);
        }
        Walk("Oylik.Server");
        projects.Should().Contain(["Oylik.Server", "Oylik.Contracts", "Oylik.Core"]);

        var dockerfile = File.ReadAllText(Path.Combine(repo, "src", "Oylik.Server", "Dockerfile"));
        dockerfile.Should().Contain("COPY Directory.Build.props ./", "versiya (Version) shu yerda");
        foreach (var p in projects)
        {
            dockerfile.Should().Contain($"COPY src/{p}/{p}.csproj src/{p}/", $"{p} restore'dan oldin");
            dockerfile.Should().Contain($"COPY src/{p}/ src/{p}/", $"{p} manbasi");
        }
    }

    /// <summary>B4 (1a): mijoz compose'i eski desktop sinxronini aniq yopadi (sukut ham false — LegacyDesktopSyncTests).</summary>
    [Fact]
    public void Server_compose_keeps_legacy_desktop_sync_off()
    {
        File.ReadAllText(Path.Combine(Repo(), "src", "Oylik.Server", "docker-compose.yml"))
            .Should().Contain("Oylik__LegacyDesktopSync: \"false\"");
    }

    /// <summary>
    /// B4 (PG17 mashqi): server ICU bilan ishlaydi — globalization-invariant rejimda ru-RU yo'q, ism saralash (NameComparer)
    /// konteynerda 500 berardi. Windows testlari buni ko'rmaydi (TestServer test jarayoni runtime'ida), shuning uchun
    /// yig'ilgan server runtimeconfig'i va Dockerfile tekshiriladi.
    /// </summary>
    [Fact]
    public void Server_runs_with_icu_not_in_globalization_invariant_mode()
    {
        var config = Path.ChangeExtension(Server, ".runtimeconfig.json");
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(config));
        var props = json.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");
        (props.TryGetProperty("System.Globalization.Invariant", out var invariant) && invariant.GetBoolean())
            .Should().BeFalse($"{config}: InvariantGlobalization=true bo'lmasin (Oylik.Server.csproj)");

        File.ReadAllText(Path.Combine(Repo(), "src", "Oylik.Server", "Dockerfile"))
            .Should().NotContain("GLOBALIZATION_INVARIANT", "tasvir muhiti ham invariant rejimni yoqmasin");
    }

    /// <summary>
    /// Server terminal/voqea Id formulalarini (<c>MD5("hik-terminal:{seriya}")</c>, <c>hik-event:…</c>) bilmasligi kerak —
    /// Id'larni agent o'zi beradi.
    /// </summary>
    [Fact]
    public void Server_does_not_know_terminal_id_formulas()
    {
        UserStrings(Server).Where(s => s.Contains("hik-terminal:", StringComparison.Ordinal) || s.Contains("hik-event:", StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    /// <summary>Yuqoridagi tekshiruv bo'sh o'tmaydi: server o'z (yangi) voqea Id formulasi satrini ko'radi.</summary>
    [Fact]
    public void Terminal_id_formula_check_sees_server_literals()
    {
        UserStrings(Server).Should().Contain(s => s.Contains("hik-tap:", StringComparison.Ordinal),
            "UserString o'qish ishlaydi (TerminalV2Endpoints.TapEventId)");
    }
}
