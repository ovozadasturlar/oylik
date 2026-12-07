using System.Text.Json;
using System.Text.RegularExpressions;

namespace Oylik.Server.Tests;

/// <summary>
/// 3h: server tasviri va compose ustidan arxitektura testi — tasvirlar aniq tegda, PG tasviri OYLIK_PG_IMAGE bilan tanlanadi
/// (3h-2: sukut 17 — mijoz bazasi major'i; eski 16 jildlar uchun almashtiriladi), root'siz, curl'siz healthcheck, ulanish
/// satrida parol yo'q (PGPASSWORD).
/// Haqiqiy tekshiruv (build + up + health) — docs/server-postgres.md §1.
/// </summary>
public sealed partial class DockerfileTests
{
    private static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private static string ServerDir()
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(SourceFile())!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Oylik.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull();
        return Path.Combine(dir!.FullName, "src", "Oylik.Server");
    }

    private static string Read(string file) => File.ReadAllText(Path.Combine(ServerDir(), file)).Replace("\r\n", "\n");

    /// <summary>Dockerfile ko'rsatmalari: izoh qatorlari tashlanadi, «\» bilan davom etgan qatorlar qo'shiladi.</summary>
    private static List<string> Instructions()
    {
        var result = new List<string>();
        var current = "";
        foreach (var raw in Read("Dockerfile").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith('#') || (line.Length == 0 && current.Length == 0))
                continue;
            if (line.EndsWith('\\'))
            {
                current += line[..^1] + " ";
                continue;
            }
            current += line;
            if (current.Trim().Length > 0)
                result.Add(current.Trim());
            current = "";
        }
        return result;
    }

    /// <summary>Oxirgi bosqich (yakuniy tasvir) ko'rsatmalari — oxirgi FROM dan keyin.</summary>
    private static List<string> FinalStage()
    {
        var all = Instructions();
        return all.Skip(all.FindLastIndex(i => i.StartsWith("FROM ", StringComparison.Ordinal))).ToList();
    }

    [GeneratedRegex(@"^mcr\.microsoft\.com/dotnet/(sdk|aspnet):\d+\.\d+\.\d+-[a-z]+(@sha256:[0-9a-f]{64})?$")]
    private static partial Regex PinnedDotnetImage();

    /// <summary>Compose'dagi har qanday postgres tasviri qatori (to'g'ridan-to'g'ri yoki o'zgaruvchi sukuti).</summary>
    [GeneratedRegex(@"^\s*image:.*postgres.*$", RegexOptions.Multiline)]
    private static partial Regex AnyPostgresImageLine();

    /// <summary>3h-2: <c>image: ${OYLIK_PG_IMAGE:-postgres:&lt;teg&gt;}</c>.</summary>
    [GeneratedRegex(@"^\s*image:\s*\$\{OYLIK_PG_IMAGE:-postgres:(?<tag>[^}\s]+)\}\s*$", RegexOptions.Multiline)]
    private static partial Regex OverridablePostgresImage();

    /// <summary>.env.example dagi namuna: <c>OYLIK_PG_IMAGE=postgres:&lt;teg&gt;</c> (izohda bo'lsa ham).</summary>
    [GeneratedRegex(@"^#?\s*OYLIK_PG_IMAGE=(?<image>\S*)\s*$", RegexOptions.Multiline)]
    private static partial Regex PostgresImageSample();

    [GeneratedRegex(@"^(?<major>\d+)\.\d+-alpine(\d+\.\d+)?$")]
    private static partial Regex PinnedPostgresTag();

    [GeneratedRegex(@"^\s*ConnectionStrings__Oylik:.*$", RegexOptions.Multiline)]
    private static partial Regex ConnectionStringLine();

    [Fact]
    public void Dotnet_base_images_are_pinned_to_an_exact_patch_and_distro()
    {
        var images = Instructions().Where(i => i.StartsWith("FROM ", StringComparison.Ordinal)).Select(i => i.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]).ToList();
        images.Should().HaveCount(2, "build (sdk) + yakuniy (aspnet)");
        images.Should().OnlyContain(i => PinnedDotnetImage().IsMatch(i), "suzuvchi teg (10.0) yo'q — masalan sdk:10.0.404-noble, aspnet:10.0.15-noble");
        images[^1].Should().StartWith("mcr.microsoft.com/dotnet/aspnet:");
    }

    [Fact]
    public void Postgres_default_image_is_an_exact_minor_tag_not_latest()
    {
        var compose = Read("docker-compose.yml");
        var match = OverridablePostgresImage().Match(compose);
        match.Success.Should().BeTrue("db tasviri: image: ${OYLIK_PG_IMAGE:-postgres:<major>.<minor>-alpine}");
        var tag = match.Groups["tag"].Value;
        var pinned = PinnedPostgresTag().Match(tag);
        pinned.Success.Should().BeTrue($"sukut postgres:{tag} — aniq minor bo'lsin (masalan 17.12-alpine), latest / 17-alpine emas");
        pinned.Groups["major"].Value.Should().Be("17",
            "sukut — mijoz bazasi major'i (17); jild boshqa major bilan ochilmaydi — sukutni o'zgartirish faqat dump → restore bilan (§7)");
    }

    [Fact]
    public void Postgres_image_is_chosen_only_through_OYLIK_PG_IMAGE()
    {
        var compose = Read("docker-compose.yml");
        AnyPostgresImageLine().Matches(compose).Select(m => m.Value.Trim()).Should().ContainSingle()
            .Which.Should().MatchRegex(OverridablePostgresImage().ToString(), "qotirilgan postgres qatori yo'q — mijoz major'i .env dan");
        // external-pg override'i db tasvirini qayta belgilamaydi (u yerda db o'chiq) — tanlov bitta joyda.
        AnyPostgresImageLine().Matches(Read("docker-compose.external-pg.yml")).Should().BeEmpty();
    }

    [Fact]
    public void Env_example_postgres_sample_is_an_exact_tag()
    {
        var samples = PostgresImageSample().Matches(Read(".env.example")).Select(m => m.Groups["image"].Value).ToList();
        samples.Should().NotBeEmpty("eski (16) jild uchun nima yozilishi namunada ko'rinsin");
        samples.Should().OnlyContain(i => i.StartsWith("postgres:", StringComparison.Ordinal) && PinnedPostgresTag().IsMatch(i.Substring("postgres:".Length)),
            "namuna aniq teg (major.minor-alpine) — latest / 16 / 16-alpine emas");
    }

    [Fact]
    public void Server_image_runs_as_a_non_root_user_on_a_high_port()
    {
        var final = FinalStage();
        var user = final.LastOrDefault(i => i.StartsWith("USER ", StringComparison.Ordinal));
        user.Should().NotBeNull("yakuniy bosqichda USER bo'lsin");
        var who = user!["USER ".Length..].Trim();
        who.Should().BeOneOf(["$APP_UID", "${APP_UID}"], "aspnet tasviridagi app foydalanuvchisi (1654)");
        final.Skip(final.IndexOf(user) + 1).Should().NotContain(i => i.StartsWith("RUN ", StringComparison.Ordinal), "USER dan keyin root talab qiladigan qadam yo'q");

        var ports = final.Single(i => i.StartsWith("ENV ASPNETCORE_HTTP_PORTS=", StringComparison.Ordinal))["ENV ASPNETCORE_HTTP_PORTS=".Length..]
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
        ports.Should().NotBeEmpty().And.OnlyContain(p => p > 1024, "root'siz faqat 1024 dan katta port ochiladi");
        final.Should().Contain($"EXPOSE {ports[0]}");
        Read("docker-compose.yml").Should().Contain($":{ports[0]}\"", "compose konteyner porti tasvirdagi bilan bir xil");
    }

    [Fact]
    public void Server_image_has_a_curl_free_health_check_on_api_health()
    {
        var final = FinalStage();
        final.Should().NotContain(i => i.Contains("curl", StringComparison.Ordinal) || i.Contains("wget", StringComparison.Ordinal),
            "aspnet tasvirida curl/wget yo'q va o'rnatilmaydi");
        var health = final.Single(i => i.StartsWith("HEALTHCHECK ", StringComparison.Ordinal));
        var cmdAt = health.IndexOf(" CMD ", StringComparison.Ordinal);
        cmdAt.Should().BePositive();
        // exec shakli: JSON massiv. JSON xato bo'lsa Docker jimgina shell shakliga o'tadi (/bin/sh — dash, /dev/tcp yo'q).
        var cmd = JsonSerializer.Deserialize<string[]>(health[(cmdAt + " CMD ".Length)..].Trim());
        cmd.Should().NotBeNull();
        cmd![0].Should().Be("bash");
        var script = cmd[^1];
        script.Should().Contain("/dev/tcp/127.0.0.1/").And.Contain("ASPNETCORE_HTTP_PORTS").And.Contain("GET /api/health ")
            .And.Contain("' 200 '").And.Contain("\"status\":\"ok\"");
        health.Should().Contain("--start-period=").And.Contain("--timeout=");
    }

    [Fact]
    public void Database_password_is_passed_as_pgpassword_not_in_the_connection_string()
    {
        var compose = Read("docker-compose.yml");
        var connection = ConnectionStringLine().Match(compose).Value;
        connection.Should().NotBeEmpty();
        connection.Should().NotContainEquivalentOf("password", "parolda «;» bo'lsa satr buziladi — parol PGPASSWORD'da");
        compose.Should().Contain("PGPASSWORD: ${OYLIK_DB_PASSWORD:-}");
        compose.Should().Contain("POSTGRES_PASSWORD: ${OYLIK_DB_PASSWORD:-}", "db ham o'sha parol bilan yaratiladi");

        ConnectionStringLine().Match(Read("docker-compose.external-pg.yml")).Value.Should().NotContainEquivalentOf("password=");
        Read(".env.example").Split('\n').Where(l => l.Contains("OYLIK_DB_CONNECTION=", StringComparison.Ordinal))
            .Should().NotBeEmpty().And.OnlyContain(l => !l.Contains("Password", StringComparison.OrdinalIgnoreCase), "namuna satri parolsiz");
    }

    /// <summary>B4 (N1): server hovuzi PG ulanish chegarasidan (sukut 100) kichik — so'rovlar to'lqini navbatda kutadi, 500 emas.</summary>
    [Fact]
    public void Connection_pool_stays_below_the_postgres_connection_limit()
    {
        var connection = ConnectionStringLine().Match(Read("docker-compose.yml")).Value;
        var size = Regex.Match(connection, @"Maximum Pool Size=(\d+)");
        size.Success.Should().BeTrue("hovuz chegarasi ulanish satrida");
        int.Parse(size.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture).Should().BeInRange(1, 90);
    }
}
