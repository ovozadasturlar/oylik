using System.Net;
using System.Text.Json;
using Oylik.Contracts;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;

namespace Oylik.Data.Agent;

/// <summary>Agent «Sozlamalar → Server» (mavjud o'rnatmaga ulanish) natijasi.</summary>
public enum AgentJoinOutcome
{
    Joined,
    UrlRequired,
    UrlInvalid,
    InstallationIdInvalid,
    CodeRequired,
    /// <summary>400 — kod yoki Kompyuter ID noto'g'ri.</summary>
    CodeWrong,
    /// <summary>409 — kod allaqachon ishlatilgan.</summary>
    CodeUsed,
    /// <summary>410 — kod muddati o'tgan.</summary>
    CodeExpired,
    /// <summary>429 — urinishlar ko'p.</summary>
    TooManyAttempts,
    /// <summary>Tarmoq/server xatosi — <see cref="AgentJoinResult.Error"/> da sabab.</summary>
    Unreachable,
    /// <summary>6.1: lokal va global manzil boshqa-boshqa serverga tegishli (ikki xil ID) — saqlanmadi.</summary>
    TwoServers,
    /// <summary>6.1: manzil eslab qolingandan boshqa server — tasdiq kerak (<see cref="AgentJoinResult.ServerId"/> yangi ID).</summary>
    DifferentServer,
    /// <summary>6.1: server ID qaytarmadi (eski server), lekin ID eslab qolingan — qabul qilinmaydi.</summary>
    ServerIdMissing,
    /// <summary>B4 (G4): kod kompyuter (desktop) uchun yaratilgan — server 400 JOIN_KIND_MISMATCH; kod ishlatilmadi.</summary>
    KindMismatch,
    /// <summary>
    /// B4 (G3): ulanishdan oldingi tekshiruv tasdiq so'raydi (<see cref="AgentJoinResult.Check"/>: boshqa o'rnatmaga o'tish, mos kelmagan
    /// tabel/ism yoki tekshirilmagan terminal) — hali hech narsa saqlanmadi; <see cref="AgentSettingsModel.ConfirmJoinAsync"/> /
    /// <see cref="AgentSettingsModel.CancelJoin"/>.
    /// </summary>
    NeedsConfirmation,
    /// <summary>B4 (G3): yangi o'rnatmada xodim yo'q, terminallarda esa foydalanuvchilar bor — ulanish to'xtatildi, hech narsa saqlanmadi.</summary>
    TargetEmpty,
}

/// <param name="ServerId">6.1: manzildagi server ID (DifferentServer — yangi ID; Joined — eslab qolingan).</param>
/// <param name="FoundLocalUrl">6.1: faqat global yozilganda LAN qidiruvi topgan lokal manzil (saqlangan).</param>
/// <param name="Check">B4 (G3): ulanishdan oldingi tekshiruv (boshqa o'rnatma va yoqilgan terminal bo'lsa); yo'q — null.</param>
public sealed record AgentJoinResult(AgentJoinOutcome Outcome, string? Error = null, int TabelBase = 0, Guid? ServerId = null, string? FoundLocalUrl = null,
    AgentJoinCheck? Check = null)
{
    public bool Ok => Outcome == AgentJoinOutcome.Joined;
}

/// <summary>B4 (G3): mos kelmagan terminal foydalanuvchisi; <see cref="ServerName"/> null — tabel yangi o'rnatmada yo'q (yoki nofaol).</summary>
public sealed record AgentJoinMismatch(string TabelNo, string TerminalName, string? ServerName);

/// <summary>B4 (G3): tekshirib bo'lmagan terminal (javob bermadi / parol saqlanmagan).</summary>
public sealed record AgentJoinUnchecked(string Terminal, string Error);

/// <summary>
/// B4 (G3): ulanishdan OLDIN — yangi o'rnatma faol xodimlari (tabel + ism) ↔ yoqilgan terminallar foydalanuvchilari (EmployeeNo + ism).
/// <see cref="Blocked"/>: o'rnatmada xodim yo'q, terminallarda foydalanuvchi bor — to'xtatiladi (agent bo'sh o'rnatmaga yozmasin).
/// <see cref="NeedsConfirmation"/>: mos kelmaganlar, tekshirilmagan terminal yoki terminalli agent boshqa o'rnatmaga o'tmoqda.
/// </summary>
/// <param name="Terminals">Yoqilgan terminallar soni.</param>
/// <param name="TerminalUsers">Terminallardagi turli tabellar soni (o'qilganlaridan).</param>
public sealed record AgentJoinCheck(Guid InstallationId, bool SwitchingInstallation, int Employees, int Terminals, int TerminalUsers,
    IReadOnlyList<AgentJoinMismatch> Mismatches, IReadOnlyList<AgentJoinUnchecked> Unchecked)
{
    public bool Blocked => Employees == 0 && TerminalUsers > 0;

    public bool NeedsConfirmation => !Blocked && (Mismatches.Count > 0 || Unchecked.Count > 0 || (SwitchingInstallation && Terminals > 0));
}

/// <summary>Agent «Sozlamalar → Server → Manzillarni saqlash» (JOIN'siz manzil to'g'rilash) natijasi.</summary>
public enum AgentUrlsOutcome
{
    Saved,
    /// <summary>Hali ulanmagan (kalit yo'q) — avval JOIN.</summary>
    NotJoined,
    /// <summary>Kalit bor, lekin shu kompyuterda ocha olmaydi — qaytadan JOIN.</summary>
    KeyUnreadable,
    UrlRequired,
    UrlInvalid,
    /// <summary>Yangi manzilda server javob bermadi — saqlanmadi; <see cref="AgentUrlsResult.Error"/> da sabab.</summary>
    Unreachable,
    /// <summary>6.1: lokal va global manzil boshqa-boshqa serverga tegishli (ikki xil ID) — saqlanmadi.</summary>
    TwoServers,
    /// <summary>6.1: manzil eslab qolingandan boshqa server — tasdiq kerak; «Ha» → <see cref="AgentSettingsModel.SwitchServerAsync"/>.</summary>
    DifferentServer,
    /// <summary>6.1: server ID qaytarmadi (eski server), lekin ID eslab qolingan — qabul qilinmaydi.</summary>
    ServerIdMissing,
}

/// <param name="ServerId">6.1: manzildagi server ID (DifferentServer — yangi ID).</param>
/// <param name="FoundLocalUrl">6.1: faqat global yozilganda LAN qidiruvi topgan lokal manzil (saqlangan).</param>
public sealed record AgentUrlsResult(AgentUrlsOutcome Outcome, string? Error = null, Guid? ServerId = null, string? FoundLocalUrl = null)
{
    public bool Ok => Outcome == AgentUrlsOutcome.Saved;
}

/// <summary>Agent «Sozlamalar → Terminal» (tekshirish/saqlash/o'chirish) natijasi.</summary>
public enum AgentTerminalOutcome
{
    Ok,
    UrlRequired,
    PasswordRequired,
    /// <summary>Terminal javob bermadi yoki parol xato — <see cref="AgentTerminalResult.Error"/> da sabab.</summary>
    Failed,
    /// <summary>«Dastlabki import: N kun» 0–<see cref="AgentConfig.MaxInitialLookBackDays"/> oralig'ida emas.</summary>
    LookBackInvalid,
    /// <summary>Bosqich 8: agent.json qoidasi buzildi (takror nom/seriya/manzil, nom uzun, 10 tadan ko'p) — <see cref="AgentTerminalResult.Error"/> da sabab.</summary>
    ConfigInvalid,
}

/// <param name="Terminal">Saqlangan (normallangan, seriyasi bilan) terminal sozlamasi.</param>
public sealed record AgentTerminalResult(AgentTerminalOutcome Outcome, TerminalInfo? Info = null, string? Error = null, TerminalConfig? Terminal = null)
{
    public bool Ok => Outcome == AgentTerminalOutcome.Ok;
}

/// <summary>«Soatni tuzatish» natijasi: tuzatishdan oldin/keyin farq (soniya) yoki xato.</summary>
public sealed record AgentClockFixResult(AgentTerminalOutcome Outcome, int? DriftBefore = null, int? DriftAfter = null, string? Error = null)
{
    public bool Ok => Outcome == AgentTerminalOutcome.Ok;
}

/// <summary>Bosqich 8: ro'yxatdagi terminal — sozlama + paroli bormi (sirlar ko'rsatilmaydi).</summary>
public sealed record AgentTerminalItem(TerminalConfig Config, bool HasPassword);

/// <summary>Sozlamalar oynasi uchun joriy holat (sir yo'q: parol/kalit faqat «bor/yo'q»). Manzillar/terminallar — agent.json.</summary>
/// <param name="ApiKeyUnreadable">Kalit bor, lekin shu kompyuterda ochib bo'lmadi (agent.secrets boshqa kompyuterdan).</param>
/// <param name="TerminalUrl">Birinchi terminal (ro'yxat bo'sh — null) — eski bitta-terminal oynasi uchun; ro'yxat — <see cref="Terminals"/>.</param>
/// <param name="InitialLookBackDays">§0.3: «Dastlabki import: N kun» (0 — faqat hozirdan).</param>
/// <param name="EmployeesSynced">Serverdan xodimlar kamida bir marta muvaffaqiyatli tortilgan (LastSyncAt bor).</param>
/// <param name="ImportConfirmed">§0.2: 0 xodimli o'rnatmada terminal importi «Davom et» bilan tasdiqlangan.</param>
/// <param name="Terminals">Bosqich 8: agent.json dagi terminallar (tartibda).</param>
/// <param name="ConfigError">Bosqich 8: agent.json xatosi (bitta qator) — oxirgi to'g'ri sozlama ko'rsatilmoqda; null — to'g'ri.</param>
public sealed record AgentSettingsSnapshot(
    string? LocalServerUrl,
    string? GlobalServerUrl,
    Guid InstallationId,
    bool ServerConfigured,
    bool ApiKeyUnreadable,
    string? TerminalUrl,
    bool TerminalHasPassword,
    bool TerminalEnabled,
    bool TerminalRequireConfirm,
    int Employees,
    string Language,
    Guid? ServerId = null,
    int InitialLookBackDays = AgentConfig.DefaultInitialLookBackDays,
    bool EmployeesSynced = false,
    bool ImportConfirmed = false,
    IReadOnlyList<AgentTerminalItem>? Terminals = null,
    string? ConfigError = null)
{
    /// <summary>
    /// §0.2: ulangan, serverdan xodimlar tortilgan va 0 ta — «Bu o'rnatmada xodim yo'q — Kompyuter ID to'g'rimi?»;
    /// terminaldan import «Davom et» (<see cref="AgentSettingsModel.ConfirmImportAsync"/>) bosilguncha kutadi.
    /// </summary>
    public bool NeedsImportConfirmation => ServerConfigured && !ApiKeyUnreadable && EmployeesSynced && Employees == 0 && !ImportConfirmed;

    public IReadOnlyList<AgentTerminalItem> TerminalList => Terminals ?? [];
}

/// <summary>
/// Bosqich 5 (reja #2 → zanjir): agentning o'z sozlamalari — desktop shart emas. Bosqich 8: sozlama agent.json/agent.secrets da
/// (<see cref="AgentStore.Config"/>, <see cref="AgentStore.Secrets"/>), holat agent.db da. UI'siz mantiq (tray oynasi shuni chaqiradi,
/// testlar ham). Server bo'limida faqat «mavjud o'rnatmaga ulanish» (JOIN, <see cref="Contracts.ClientKind.Agent"/>) — yangi
/// ro'yxatdan o'tish agentda yo'q. Saqlangach <see cref="AgentStore.StateChanged"/> orqali agent sikli darhol yangi sozlama bilan ishlaydi.
/// </summary>
/// <param name="serverHttp">Testlar uchun: manzil → HttpClient (TestServer); null — oddiy tarmoq.</param>
/// <param name="terminalClientFactory">Testlar uchun: (url, parol) → terminal mijozi; null — haqiqiy ISAPI.</param>
/// <param name="discovery">6.1: faqat global yozilganda lokal serverni LAN'dan qidirish; null — qidirilmaydi (testlar).</param>
public sealed class AgentSettingsModel(
    AgentStore store,
    TimeProvider? clock = null,
    Func<string, HttpClient?>? serverHttp = null,
    Func<string, string, HikTerminalClient>? terminalClientFactory = null,
    Action<string>? log = null,
    ServerDiscovery? discovery = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<string, string, HikTerminalClient> _terminalClient =
        terminalClientFactory ?? ((url, pass) => new HikTerminalClient(url, "admin", pass));
    private readonly Action<string> _log = log ?? (_ => { });

    public AgentStore Store => store;

    /// <summary>Oxirgi o'qilgan holat (<see cref="LoadAsync"/> dan keyin).</summary>
    public AgentSettingsSnapshot? Current { get; private set; }

    /// <summary>Sozlama saqlandi (oyna uchun; sikl <see cref="AgentStore.StateChanged"/> ni o'zi eshitadi).</summary>
    public event Action? Saved;

    /// <summary>Bazani ochadi (yo'q bo'lsa yaratadi) va joriy sozlamani qaytaradi.</summary>
    public async Task<AgentSettingsSnapshot> LoadAsync(CancellationToken ct = default)
    {
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        return Current = await SnapshotAsync(ct);
    }

    /// <summary>
    /// Holat bazadan qayta o'qiladi: xizmat + tray topologiyasida tray (shu model) o'z <see cref="AgentStore"/>'ida, <c>LastSyncAt</c>,
    /// <c>ServerId</c> va boshqalarni esa xizmat o'z jarayonida yozadi — <see cref="AgentStore.State"/> (xotira nusxasi) eskirgan bo'ladi.
    /// </summary>
    private async Task RefreshStateAsync(CancellationToken ct)
    {
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        else
            await store.RefreshAsync(ct);
    }

    private async Task<AgentSettingsSnapshot> SnapshotAsync(CancellationToken ct)
    {
        await RefreshStateAsync(ct);
        var s = store.State;
        var config = store.Config;
        var employees = await store.RunAsync(db => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(db.Employees, ct), ct);
        var first = config.Terminals.FirstOrDefault();
        return new AgentSettingsSnapshot(
            config.Server.LocalUrl, config.Server.GlobalUrl, s.InstallationId ?? Guid.Empty,
            ServerConfigured: store.ServerConfigured,
            ApiKeyUnreadable: store.Secrets.ServerApiKeyUnreadable,
            first?.Url,
            TerminalHasPassword: first is not null && store.Secrets.HasTerminalPassword(first.Key),
            TerminalEnabled: first?.Enabled ?? false,
            TerminalRequireConfirm: first?.RequireConfirm ?? false,
            employees,
            s.Language,
            s.ServerId,
            config.InitialLookBackDays,
            EmployeesSynced: s.LastSyncAt is not null,
            ImportConfirmed: s.ImportConfirmed,
            Terminals: config.Terminals.Select(t => new AgentTerminalItem(t, store.Secrets.HasTerminalPassword(t.Key))).ToList(),
            ConfigError: store.ConfigError);
    }

    /// <summary>
    /// §0.2: foydalanuvchi «Davom et» bosdi — 0 xodimli o'rnatmada ham terminaldan xodim/voqea importi boshlansin
    /// (agent.db da bayroq; boshqa o'rnatmaga ulanishda qaytadan so'raladi). Sikl <see cref="AgentStore.StateChanged"/> bilan uyg'onadi.
    /// </summary>
    public async Task ConfirmImportAsync(CancellationToken ct = default)
    {
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        await store.UpdateStateAsync(s => s.ImportConfirmed = true, ct);
        Current = await SnapshotAsync(ct);
        _log("Xodimsiz o'rnatmada terminaldan import tasdiqlandi («Davom et»)");
        Saved?.Invoke();
    }

    // ---------- 6.1: server kimligi (ikki manzil bitta server), LAN qidiruvi ----------

    private enum IdentityCheck { Ok, Unreachable, TwoServers, DifferentServer, ServerIdMissing }

    /// <param name="ServerId">Tirik manzil(lar) qaytargan ID (eski server — null).</param>
    private sealed record Identity(IdentityCheck Check, Guid? ServerId = null, int? LanPort = null, string? Error = null);

    /// <summary>
    /// Ikkala manzil anonim health bilan tekshiriladi: ikkalasi tirik va ID'lari har xil → <see cref="IdentityCheck.TwoServers"/>;
    /// eslab qolingan ID bor va manzil boshqa ID → <see cref="IdentityCheck.DifferentServer"/> (tasdiqsiz), ID'siz → ServerIdMissing;
    /// hech biri javob bermasa → Unreachable. Kalit/kod bu yerda yuborilmaydi.
    /// </summary>
    private async Task<Identity> ProbeIdentityAsync(string? local, string? global, bool switchConfirmed, CancellationToken ct)
    {
        string? error = null;
        async Task<HealthResponse?> Probe(string url)
        {
            try
            {
                return await ServerConnection.ProbeAsync(url, serverHttp, ct);
            }
            catch (Exception ex) when (ex is ServerException or HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
            {
                error = ex.Message;
                return null;
            }
        }
        var localHealth = local is null ? null : await Probe(local);
        var globalHealth = global is null ? null : await Probe(global);
        if (localHealth is null && globalHealth is null)
            return new(IdentityCheck.Unreachable, Error: error);
        if (localHealth is not null && globalHealth is not null && localHealth.ServerId != globalHealth.ServerId)
            return new(IdentityCheck.TwoServers);
        var alive = localHealth ?? globalHealth!;
        var id = alive.ServerId;
        if (store.State.ServerId is { } known)
        {
            if (id is null)
                return new(IdentityCheck.ServerIdMissing);
            if (id != known && !switchConfirmed)
                return new(IdentityCheck.DifferentServer, id, alive.LanPort);
        }
        return new(IdentityCheck.Ok, id, alive.LanPort);
    }

    /// <summary>
    /// Faqat global yozilganda: lokal serverni LAN'dan ID bo'yicha qidiradi (force — Sozlamalardagi tekshiruv). Topilsa
    /// <c>http://ip:port</c> qaytadi va agent.json ga yoziladi; topilmasa null (faqat domen qoladi). Qidiruv bo'lmasa (null) yoki ID yo'q — null.
    /// </summary>
    private async Task<string?> DiscoverLocalAsync(Guid? serverId, int? lanPort, CancellationToken ct)
    {
        if (discovery is null || serverId is not { } id)
            return null;
        try
        {
            var found = await discovery.FindAsync(id, ServerDiscovery.PortFor(lanPort, null), force: true, ct);
            if (found is null)
                return null;
            found = ServerClient.NormalizeUrl(found);
            await store.SaveConfigAsync(c => c.WithServer(found, c.Server.GlobalUrl), ct);
            _log($"Server lokal manzili topildi: {found}");
            return found;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            _log($"Lokal server qidiruvi: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 6.1: tasdiqlangan o'tish — yangi server ID eslab qolinadi, ulanish kaliti bekor (holat «Ulanmagan», hub to'xtaydi), manzillar
    /// agent.json ga yoziladi; Kompyuter ID qoladi. Qaytadan ulanish (JOIN) kerak.
    /// </summary>
    public async Task SwitchServerAsync(Guid? newServerId, string? localUrl, string? globalUrl, CancellationToken ct = default)
    {
        var (local, global, urls) = CleanUrls(localUrl, globalUrl);
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        store.Secrets.SetServerApiKey(null);
        if (urls == UrlCheck.Ok)
            await store.SaveConfigAsync(c => c.WithServer(local, global), ct);
        await store.UpdateStateAsync(s =>
        {
            s.ServerId = newServerId;
            s.AgentId = null;
            s.EmployeesSyncedAt = null;
        }, ct);
        Current = await SnapshotAsync(ct);
        _log($"Boshqa serverga o'tildi ({newServerId?.ToString() ?? "ID yo'q"}) — ulanish kaliti bekor, qaytadan ulanish kerak");
        Saved?.Invoke();
    }

    // ---------- Server: mavjud o'rnatmaga ulanish (JOIN, Kind = Agent) ----------

    /// <summary>B4 (G3): JOIN bo'lgan, tekshiruvi tasdiq kutayotgan ulanish — kalit faqat xotirada (oyna yopilsa yo'qoladi, saqlanmaydi).</summary>
    private sealed record PendingJoin(string? Local, string? Global, JoinInstallationResponse Response, Guid? ServerId, int? LanPort, AgentJoinCheck? Check);

    private PendingJoin? _pending;

    /// <summary>B4 (G3): tasdiq kutayotgan ulanish tekshiruvi; yo'q — null.</summary>
    public AgentJoinCheck? PendingJoinCheck => _pending?.Check;

    /// <summary>
    /// Asosiy kompyuterdagi o'rnatmaga Agent kaliti bilan ulanadi: server manzil(lar)i, asosiy Kompyuter ID va 6 xonali kod →
    /// o'z API kaliti (agent.secrets), manzillar agent.json ga. Xodimlar pull kursori boshidan. Xatolar natijada (otilmaydi).
    /// B4: boshqa o'rnatmaga (yoki yangi agent terminallar bilan) ulanishdan OLDIN tekshiruv (<see cref="AgentJoinCheck"/>) — bo'sh
    /// o'rnatma to'xtatiladi (<see cref="AgentJoinOutcome.TargetEmpty"/>), mos kelmaganlar/o'tish tasdiq bilan
    /// (<see cref="AgentJoinOutcome.NeedsConfirmation"/> → <see cref="ConfirmJoinAsync"/>). Qo'llanganda (<see cref="ApplyJoinAsync"/>)
    /// boshqa o'rnatmada: xodim keshi va yozuv/yuz belgilari tozalanadi, terminal kursorlari SAQLANADI (Epoch++; oldingi tanishlar
    /// qayta o'qilmaydi va qayta yuborilmaydi), jo'natilmagan tanishlar yangi o'rnatmaga ketadi, import tasdig'i qaytadan.
    /// O'sha Kompyuter ID ga qayta ulanish — tekshiruvsiz, hech narsa tozalanmaydi. Kod turi desktop bo'lsa —
    /// <see cref="AgentJoinOutcome.KindMismatch"/>.
    /// </summary>
    /// <param name="switchConfirmed">6.1: foydalanuvchi boshqa serverga o'tishni tasdiqladi (avvalgi natija DifferentServer).</param>
    public async Task<AgentJoinResult> JoinAsync(string? localUrl, string? globalUrl, string? installationId, string? code, CancellationToken ct = default,
        bool switchConfirmed = false)
    {
        var (local, global, urls) = CleanUrls(localUrl, globalUrl);
        if (urls == UrlCheck.Required)
            return new(AgentJoinOutcome.UrlRequired);
        if (urls == UrlCheck.Invalid)
            return new(AgentJoinOutcome.UrlInvalid);
        if (!Guid.TryParse(installationId?.Trim(), out var mainId) || mainId == Guid.Empty)
            return new(AgentJoinOutcome.InstallationIdInvalid);
        var joinCode = string.IsNullOrWhiteSpace(code) ? null : code.Trim();
        if (joinCode is null)
            return new(AgentJoinOutcome.CodeRequired);

        await RefreshStateAsync(ct); // ServerId/InstallationId — xizmat yozgan bo'lishi mumkin
        _pending = null;
        var name = $"{Environment.MachineName} (agent)";
        try
        {
            // 6.1: avval kimlik — boshqa serverga kod yuborilmaydi.
            var identity = await ProbeIdentityAsync(local, global, switchConfirmed, ct);
            switch (identity.Check)
            {
                case IdentityCheck.Unreachable:
                    return new(AgentJoinOutcome.Unreachable, identity.Error);
                case IdentityCheck.TwoServers:
                    return new(AgentJoinOutcome.TwoServers);
                case IdentityCheck.DifferentServer:
                    return new(AgentJoinOutcome.DifferentServer, ServerId: identity.ServerId);
                case IdentityCheck.ServerIdMissing:
                    return new(AgentJoinOutcome.ServerIdMissing);
            }
            var res = await HttpAgentServer.JoinAsAgentAsync(local, global, mainId, joinCode, name, _clock, serverHttp, ct, knownServerId: identity.ServerId);
            var sameInstallation = store.State.InstallationId == res.InstallationId;
            var check = sameInstallation || !store.Config.Terminals.Any(t => t.Enabled)
                ? null
                : await CheckJoinAsync(local, global, res, identity.ServerId, switching: store.State.InstallationId is not null, ct);
            var pending = new PendingJoin(local, global, res, identity.ServerId, identity.LanPort, check);
            if (check is { Blocked: true })
            {
                _log("Ulanish to'xtatildi: yangi o'rnatmada xodim yo'q, terminallarda esa foydalanuvchilar bor — Kompyuter ID ni tekshiring " +
                     "(sozlama o'zgarmadi, olingan server kaliti saqlanmadi)");
                return new(AgentJoinOutcome.TargetEmpty, ServerId: identity.ServerId, Check: check);
            }
            if (check is { NeedsConfirmation: true })
            {
                _pending = pending;
                return new(AgentJoinOutcome.NeedsConfirmation, TabelBase: res.TabelBase, ServerId: identity.ServerId, Check: check);
            }
            return await ApplyJoinAsync(pending, ct);
        }
        catch (ServerIdentityException ex)
        {
            _log(ex.Message);
            return new(AgentJoinOutcome.DifferentServer, ex.Message, ServerId: ex.Actual);
        }
        catch (ServerException ex)
        {
            if (ex.Code == Oylik.Contracts.V2.ProblemCodes.JoinKindMismatch)
                _log($"Ulanish kodi agent uchun emas: {ex.Message}");
            return new(ex switch
            {
                { Status: HttpStatusCode.BadRequest, Code: Oylik.Contracts.V2.ProblemCodes.JoinKindMismatch } => AgentJoinOutcome.KindMismatch,
                { Status: HttpStatusCode.BadRequest } => AgentJoinOutcome.CodeWrong,
                { Status: HttpStatusCode.Conflict } => AgentJoinOutcome.CodeUsed,
                { Status: HttpStatusCode.Gone } => AgentJoinOutcome.CodeExpired,
                { Status: HttpStatusCode.TooManyRequests } => AgentJoinOutcome.TooManyAttempts,
                _ => AgentJoinOutcome.Unreachable,
            }, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            _log($"Mavjud o'rnatmaga ulanish: {ex.Message}");
            return new(AgentJoinOutcome.Unreachable, ex.Message);
        }
    }

    /// <summary>B4 (G3): foydalanuvchi tekshiruv natijasini ko'rib «Ha» dedi — kutayotgan ulanish qo'llanadi.</summary>
    public async Task<AgentJoinResult> ConfirmJoinAsync(CancellationToken ct = default)
    {
        var pending = _pending ?? throw new InvalidOperationException("Tasdiq kutayotgan ulanish yo'q");
        _pending = null;
        _log("Ulanish tekshiruvi foydalanuvchi tomonidan tasdiqlandi");
        return await ApplyJoinAsync(pending, ct);
    }

    /// <summary>B4 (G3): tekshiruvdan keyin «Yo'q» — hech narsa saqlanmaydi (olingan kalit tashlanadi).</summary>
    public void CancelJoin()
    {
        if (_pending is null)
            return;
        _pending = null;
        _log("Ulanish bekor qilindi (tekshiruvdan keyin) — sozlama o'zgarmadi, olingan server kaliti saqlanmadi");
    }

    /// <summary>JOIN natijasini saqlaydi (kalit, manzillar, holat); boshqa o'rnatma bo'lsa — G1 qoidasi (kesh, Epoch, outbox qoladi).</summary>
    private async Task<AgentJoinResult> ApplyJoinAsync(PendingJoin p, CancellationToken ct)
    {
        var res = p.Response;
        var otherInstallation = store.State.InstallationId is { } previous && previous != res.InstallationId;
        if (otherInstallation)
        {
            // Avval kesh (StateChanged'dan oldin — sikl uyg'onganda kesh allaqachon toza).
            var removed = await store.ClearEmployeesAsync(ct);
            await store.DiscardUnsentEventsAsync(ct); // v4 outbox (eski o'rnatma xodim Id'lari) — v5 da tanishga ko'chgan, qolgani yuborilmaydi
            var cursors = await store.BumpCursorEpochsAsync(ct);
            var unsent = await store.CountUnsentTapsAsync(ct);
            _log($"Boshqa o'rnatmaga o'tildi: xodim keshi tozalandi ({removed} xodim, yozuv/yuz belgilari bilan); {cursors} terminal kursori " +
                 $"saqlandi (epoch +1) — oldingi tanishlar qayta o'qilmaydi va qayta yuborilmaydi; {unsent} jo'natilmagan tanish yangi o'rnatmaga yuboriladi");
        }
        store.Secrets.SetServerApiKey(res.ApiKey);
        await store.SaveConfigAsync(c => c.WithServer(p.Local, p.Global), ct);
        await store.UpdateStateAsync(s =>
        {
            s.InstallationId = res.InstallationId;
            s.TabelBase = res.TabelBase;
            s.ServerId = p.ServerId; // birinchi muvaffaqiyatli ulanishda eslab qolinadi (yoki tasdiqlangan yangi)
            s.AgentId = null; // birinchi holat hisobotida server beradi
            s.EmployeesSyncedAt = null;
            s.LastSyncAt = null;
            s.LastStatusReportAt = null;
            if (otherInstallation)
                s.ImportConfirmed = false; // yangi o'rnatmada xodim 0 bo'lsa — qaytadan «Davom et»
        }, ct);
        var found = p.Local is null ? await DiscoverLocalAsync(p.ServerId, p.LanPort, ct) : null;
        Current = await SnapshotAsync(ct);
        _log("Mavjud o'rnatmaga agent sifatida ulandi");
        Saved?.Invoke();
        return new(AgentJoinOutcome.Joined, TabelBase: res.TabelBase, ServerId: p.ServerId, FoundLocalUrl: found, Check: p.Check);
    }

    /// <summary>
    /// B4 (G3): yangi kalit bilan o'rnatma xodimlari (faqat faol) ↔ yoqilgan terminallar foydalanuvchilari (parallel). Mos kelmagan:
    /// tabel o'rnatmada yo'q yoki ism boshqa (<see cref="SameName"/>). Natija logga yoziladi.
    /// </summary>
    private async Task<AgentJoinCheck> CheckJoinAsync(string? local, string? global, JoinInstallationResponse res, Guid? serverId, bool switching, CancellationToken ct)
    {
        IReadOnlyList<EmployeeDto> remote;
        using (var connection = new ServerConnection(local, global, res.ApiKey, _clock, serverHttp, new ServerConnectionOptions { KnownServerId = serverId }))
            remote = await new HttpAgentServer(connection).GetEmployeesAsync(null, ct);
        var active = remote.Where(e => e.IsActive).ToList();
        var byTabel = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in active)
            if (TabelKey(e.TabelNo) is { } k)
                byTabel.TryAdd(k, e.FullName);

        var terminals = store.Config.Terminals.Where(t => t.Enabled).ToList();
        var reads = await Task.WhenAll(terminals.Select(t => ReadTerminalUsersAsync(t, ct)));
        var mismatches = new List<AgentJoinMismatch>();
        var notChecked = new List<AgentJoinUnchecked>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (terminal, users, error) in reads)
        {
            if (users is null)
            {
                notChecked.Add(new(terminal.Name, error ?? ""));
                continue;
            }
            foreach (var u in users)
            {
                if (TabelKey(u.EmployeeNo) is not { } k || !seen.Add(k))
                    continue;
                if (!byTabel.TryGetValue(k, out var serverName))
                    mismatches.Add(new(k, u.Name, null));
                else if (!SameName(u.Name, serverName))
                    mismatches.Add(new(k, u.Name, serverName));
            }
        }
        var ordered = mismatches.OrderBy(m => long.TryParse(m.TabelNo, out var n) ? n : long.MaxValue).ThenBy(m => m.TabelNo, StringComparer.Ordinal).ToList();
        var check = new AgentJoinCheck(res.InstallationId, switching, active.Count, terminals.Count, seen.Count, ordered, notChecked);
        LogCheck(check);
        return check;
    }

    private async Task<(TerminalConfig Terminal, IReadOnlyList<TerminalUser>? Users, string? Error)> ReadTerminalUsersAsync(TerminalConfig terminal, CancellationToken ct)
    {
        var password = store.Secrets.GetTerminalPassword(terminal.Key);
        if (string.IsNullOrEmpty(password))
            return (terminal, null, "parol saqlanmagan");
        try
        {
            using var client = _terminalClient(terminal.Url, password);
            return (terminal, await client.ListUsersAsync(ct), null);
        }
        catch (Exception ex) when (ex is TerminalException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (terminal, null, ex.Message);
        }
    }

    private void LogCheck(AgentJoinCheck c)
    {
        const int Shown = 20;
        var text = new System.Text.StringBuilder(
            $"Ulanishdan oldingi tekshiruv (o'rnatma {c.InstallationId}{(c.SwitchingInstallation ? ", boshqa o'rnatmaga o'tish" : "")}): " +
            $"{c.Employees} faol xodim, {c.Terminals} terminalda {c.TerminalUsers} foydalanuvchi, mos kelmagan {c.Mismatches.Count}");
        foreach (var m in c.Mismatches.Take(Shown))
            text.Append(m.ServerName is null
                ? $"; tabel {m.TabelNo} («{m.TerminalName}») o'rnatmada yo'q"
                : $"; tabel {m.TabelNo}: terminalda «{m.TerminalName}», o'rnatmada «{m.ServerName}»");
        if (c.Mismatches.Count > Shown)
            text.Append($"; … yana {c.Mismatches.Count - Shown}");
        foreach (var u in c.Unchecked)
            text.Append($"; terminal «{u.Terminal}» tekshirilmadi: {u.Error}");
        _log(text.ToString());
    }

    /// <summary>Tabel kaliti: bo'shliqsiz; raqam bo'lsa boshidagi nollarsiz («007» = «7»).</summary>
    private static string? TabelKey(string? tabel)
    {
        var t = tabel?.Trim();
        if (string.IsNullOrEmpty(t))
            return null;
        return long.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? n.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : t;
    }

    /// <summary>
    /// B4 (G3): ism mosligi — bo'shliq va registr farqsiz; qisqasi uzunining butun so'zli boshi bo'lsa ham mos («Олим» ~ «Олим Каримов»),
    /// 15+ belgili bosh ham (terminal ismni baytlar bo'yicha qirqadi).
    /// </summary>
    public static bool SameName(string terminalName, string serverName)
    {
        static string Norm(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        var (a, b) = (Norm(terminalName), Norm(serverName));
        if (a == b)
            return true;
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        if (shorter.Length == 0 || !longer.StartsWith(shorter, StringComparison.Ordinal))
            return false;
        return longer[shorter.Length] == ' ' || shorter.Length >= 15;
    }

    /// <summary>
    /// Server manzil(lar)ini JOIN'siz to'g'rilaydi — server o'sha, kalit o'sha, faqat IP/domen o'zgardi (desktopdagi «Manzillarni
    /// saqlash» kabi). 6.1: ikkala manzil anonim health bilan tekshiriladi — o'sha server (ID mos) bo'lsa faqat manzillar agent.json ga
    /// yoziladi; kalit, Kompyuter ID, kursorlar o'zgarmaydi; birinchi marta ID eslab qolinadi; faqat global yozilsa lokal LAN'dan qidiriladi.
    /// Boshqa server → <see cref="AgentUrlsOutcome.DifferentServer"/> (tasdiq → <see cref="SwitchServerAsync"/>). Sikl
    /// <see cref="AgentStore.StateChanged"/> orqali uyg'onib ulanishni (va hubni) yangi manzil bilan qayta quradi.
    /// Ulanmagan bo'lsa — <see cref="AgentUrlsOutcome.NotJoined"/> (avval JOIN).
    /// </summary>
    public async Task<AgentUrlsResult> SaveServerUrlsAsync(string? localUrl, string? globalUrl, CancellationToken ct = default)
    {
        var (local, global, urls) = CleanUrls(localUrl, globalUrl);
        if (urls == UrlCheck.Required)
            return new(AgentUrlsOutcome.UrlRequired);
        if (urls == UrlCheck.Invalid)
            return new(AgentUrlsOutcome.UrlInvalid);
        await RefreshStateAsync(ct);
        if (store.Secrets.ServerApiKeyUnreadable)
            return new(AgentUrlsOutcome.KeyUnreadable);
        if (!store.ServerConfigured)
            return new(AgentUrlsOutcome.NotJoined);
        // Manzil o'sha serverga tegishli ekanini tekshiramiz (ID) — xato manzil agentni oflayn qilib qo'ymasin, kalit begona serverga ketmasin.
        var identity = await ProbeIdentityAsync(local, global, switchConfirmed: false, ct);
        switch (identity.Check)
        {
            case IdentityCheck.Unreachable:
                _log($"Server manzilini tekshirish: {identity.Error}");
                return new(AgentUrlsOutcome.Unreachable, identity.Error);
            case IdentityCheck.TwoServers:
                return new(AgentUrlsOutcome.TwoServers);
            case IdentityCheck.DifferentServer:
                return new(AgentUrlsOutcome.DifferentServer, ServerId: identity.ServerId);
            case IdentityCheck.ServerIdMissing:
                return new(AgentUrlsOutcome.ServerIdMissing);
        }
        var current = store.Config.Server;
        if (local != current.LocalUrl || global != current.GlobalUrl)
        {
            await store.SaveConfigAsync(c => c.WithServer(local, global), ct);
            _log("Server manzillari yangilandi (kalit o'sha)");
        }
        if (store.State.ServerId is null && identity.ServerId is not null)
            await store.UpdateStateAsync(st => st.ServerId ??= identity.ServerId, ct); // birinchi muvaffaqiyatli ulanishda eslab qolinadi
        var found = local is null ? await DiscoverLocalAsync(identity.ServerId, identity.LanPort, ct) : null;
        Current = await SnapshotAsync(ct);
        Saved?.Invoke();
        return new(AgentUrlsOutcome.Saved, ServerId: identity.ServerId, FoundLocalUrl: found);
    }

    private enum UrlCheck { Ok, Required, Invalid }

    /// <summary>Lokal/global manzillar: bo'shlar null, qolganlar tekshirilib normallanadi (kamida bittasi kerak).</summary>
    private static (string? Local, string? Global, UrlCheck Check) CleanUrls(string? localUrl, string? globalUrl)
    {
        static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var local = Clean(localUrl);
        var global = Clean(globalUrl);
        if (local is null && global is null)
            return (null, null, UrlCheck.Required);
        if ((local is not null && !ServerClient.IsValidUrl(local)) || (global is not null && !ServerClient.IsValidUrl(global)))
            return (null, null, UrlCheck.Invalid);
        return (local is null ? null : ServerClient.NormalizeUrl(local), global is null ? null : ServerClient.NormalizeUrl(global), UrlCheck.Ok);
    }

    // ---------- Terminallar (agent.json ro'yxati; parol — agent.secrets) ----------

    /// <summary>Manzil va parolni tekshiradi (deviceInfo). <paramref name="password"/> bo'sh — shu manzildagi terminalning saqlangan paroli.</summary>
    public async Task<AgentTerminalResult> TestTerminalAsync(string? url, string? password, CancellationToken ct = default)
    {
        var p = await PrepareTerminalAsync(url, password, existingKey: null, ct);
        if (p.Outcome != AgentTerminalOutcome.Ok)
            return new(p.Outcome);
        try
        {
            using var client = _terminalClient(p.Url, p.Password);
            return new(AgentTerminalOutcome.Ok, await client.GetInfoAsync(ct));
        }
        catch (Exception ex) when (ex is TerminalException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new(AgentTerminalOutcome.Failed, Error: ex.Message);
        }
    }

    /// <summary>
    /// Eski bitta-terminal oynasi: ro'yxatdagi BIRINCHI terminalni yangilaydi (yo'q bo'lsa «Terminal 1» qo'shadi); rejim —
    /// tasdiq bilan → <see cref="TerminalMode.Button"/>, aks holda <see cref="TerminalMode.Auto"/>. Tafsilot — <see cref="SaveTerminalAsync(TerminalConfig, string?, string?, int?, CancellationToken)"/>.
    /// </summary>
    /// <param name="initialLookBackDays">§0.3: «Dastlabki import: N kun» (0–30; 0 — faqat hozirdan; agent.json) ; null — o'zgarmaydi.</param>
    public Task<AgentTerminalResult> SaveTerminalAsync(string? url, string? password, bool enabled, bool requireConfirm, CancellationToken ct = default,
        int? initialLookBackDays = null)
    {
        var first = store.IsOpen ? store.Config.Terminals.FirstOrDefault() : null;
        var draft = (first ?? new TerminalConfig()) with
        {
            Url = url?.Trim() ?? "",
            Enabled = enabled,
            Mode = requireConfirm ? TerminalMode.Button : first is { Mode: TerminalMode.In or TerminalMode.Out } ? first.Mode : TerminalMode.Auto,
        };
        return SaveTerminalAsync(draft, password, first?.Key, initialLookBackDays, ct);
    }

    /// <summary>
    /// Bosqich 8: terminalni ro'yxatga qo'shadi/yangilaydi (agent.json) — parol agent.secrets ga (bo'sh — saqlangani qoladi).
    /// Yoqilganda terminalga ulanib seriya olinadi (kalit seriya bo'ladi), rejim (tugma bor/yo'q) terminalga yoziladi. Ro'yxat qoidasi
    /// buzilsa (takror nom/seriya/manzil, nom uzun) — <see cref="AgentTerminalOutcome.ConfigInvalid"/>. Kursorga tegilmaydi — yangi
    /// terminalda 0: agent sikli birinchi pollda tarixni import qiladi (<see cref="AgentConfig.InitialLookBackDays"/> kun).
    /// </summary>
    /// <param name="replaceKey">Tahrirda — eski kalit (manzil/seriya o'zgarsa ham o'sha qator yangilanadi); null — yangi.</param>
    public async Task<AgentTerminalResult> SaveTerminalAsync(TerminalConfig draft, string? password, string? replaceKey = null, int? initialLookBackDays = null,
        CancellationToken ct = default)
    {
        if (initialLookBackDays is < 0 or > AgentConfig.MaxInitialLookBackDays)
            return new(AgentTerminalOutcome.LookBackInvalid);
        var p = await PrepareTerminalAsync(draft.Url, password, replaceKey ?? draft.Key, ct);
        if (p.Outcome != AgentTerminalOutcome.Ok)
            return new(p.Outcome);
        var terminal = draft with { Url = p.Url, Serial = draft.Serial.Trim(), Name = draft.Name.Trim() };
        TerminalInfo? info = null;
        if (terminal.Enabled)
        {
            try
            {
                using var client = _terminalClient(p.Url, p.Password);
                info = await client.GetInfoAsync(ct);
                await client.SetAttendanceModeAsync(terminal.RequireConfirm, ct);
                await client.SetAttendanceKeysAsync(terminal.RequireConfirm, ct);
            }
            catch (Exception ex) when (ex is TerminalException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _log($"Terminal sozlamasini saqlashda xato: {ex.Message}");
                return new(AgentTerminalOutcome.Failed, Error: ex.Message);
            }
            if (!string.IsNullOrWhiteSpace(info.SerialNumber))
                terminal = terminal with { Serial = info.SerialNumber.Trim() };
        }
        var oldKey = replaceKey ?? terminal.Key;
        // Parol avval yangi kalitga (Save ro'yxatda yo'q kalitlarni tozalaydi — KeepOnly); xato bo'lsa qaytariladi.
        store.Secrets.SetTerminalPassword(terminal.Key, p.Password);
        AgentConfig saved;
        try
        {
            saved = await store.SaveConfigAsync(c =>
            {
                var next = c.WithTerminal(terminal, oldKey);
                var dup = next.Validate();
                if (dup.Count > 0)
                    throw new AgentConfigException(dup);
                return next;
            }, ct);
        }
        catch (AgentConfigException ex)
        {
            if (terminal.Key != oldKey)
                store.Secrets.SetTerminalPassword(terminal.Key, null);
            return new(AgentTerminalOutcome.ConfigInvalid, Error: string.Join("; ", ex.Errors.Select(e => e.Message)));
        }
        var savedTerminal = saved.FindByKey(terminal.Key) ?? saved.Terminals.First(t => t.Url == terminal.Url);
        if (oldKey != savedTerminal.Key)
            await store.RenameCursorAsync(oldKey, savedTerminal.Key, ct);
        if (initialLookBackDays is { } days && days != store.Config.InitialLookBackDays)
            await store.SaveConfigAsync(c => c.WithInitialLookBackDays(days), ct);
        Current = await SnapshotAsync(ct);
        _log($"Terminal sozlamasi saqlandi: {savedTerminal.Name} ({TerminalModes.Code(savedTerminal.Mode)}, {(savedTerminal.Enabled ? "yoqilgan" : "o'chiq")}), dastlabki import {store.Config.InitialLookBackDays} kun");
        Saved?.Invoke();
        return new(AgentTerminalOutcome.Ok, info, Terminal: savedTerminal);
    }

    /// <summary>
    /// §0.3 / B4 (G2): «Dastlabki import: N kun» alohida saqlash (oynada maydon o'zgarganda) — agent.json <c>initialLookBackDays</c>.
    /// 0–30 dan tashqari — false.
    /// </summary>
    public async Task<bool> SaveInitialLookBackDaysAsync(int days, CancellationToken ct = default)
    {
        if (days is < 0 or > AgentConfig.MaxInitialLookBackDays)
            return false;
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        if (store.Config.InitialLookBackDays != days)
        {
            await store.SaveConfigAsync(c => c.WithInitialLookBackDays(days), ct);
            _log($"Dastlabki import: {days} kun (agent.json)");
        }
        Current = await SnapshotAsync(ct);
        return true;
    }

    // ---------- §6: yangi oyna — terminal amallari, jurnal, til ----------

    /// <summary>Keshdagi faol xodimlar (tabel bo'yicha) — «Yuz olish» uchun tanlov.</summary>
    public async Task<IReadOnlyList<AgentEmployee>> ListEmployeesAsync(CancellationToken ct = default)
    {
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        return (await store.GetEmployeesAsync(ct)).Where(e => e.IsActive && e.TabelNo > 0).ToList();
    }

    /// <summary>Oynadan buyruq (CaptureFace/PushAll/WipeUsers) — baza navbatiga; sikl (shu yoki xizmat jarayoni) bajaradi. Qaytaradi Id.</summary>
    /// <param name="terminalKey">Bosqich 8: qaysi terminalga (<see cref="TerminalConfig.Key"/>); null — faol terminal.</param>
    public async Task<Guid> EnqueueCommandAsync(TerminalCommandType type, Guid? employeeId = null, CancellationToken ct = default, string? terminalKey = null)
    {
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        var id = await store.EnqueueLocalCommandAsync(type, employeeId, _clock.GetUtcNow(), ct, terminalKey);
        _log($"Oynadan buyruq navbatga qo'yildi: {type}");
        Saved?.Invoke(); // alohida jarayonda — xizmatga «wake»
        return id;
    }

    public Task<AgentCommandLog?> GetCommandAsync(Guid id, CancellationToken ct = default) => store.GetCommandAsync(id, ct);

    public Task<List<AgentCommandLog>> RecentCommandsAsync(int limit = 20, CancellationToken ct = default) => store.GetCommandLogAsync(limit, ct);

    /// <summary>Tray/oyna tili (agent.db) — "uz-Latn" / "uz-Cyrl" / "ru".</summary>
    public async Task SetLanguageAsync(string code, CancellationToken ct = default)
    {
        await RefreshStateAsync(ct);
        if (store.State.Language != code)
            await store.UpdateStateAsync(s => s.Language = code, ct);
        Current = await SnapshotAsync(ct);
        Saved?.Invoke();
    }

    /// <summary>Jurnal: bugungi (yoki oxirgi) log faylining so'nggi qatorlari — yangi avval.</summary>
    public IReadOnlyList<string> ReadLogTail(int lines = 40)
    {
        var dir = Path.Combine(store.Directory, "logs");
        try
        {
            var file = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "agent-*.log").OrderByDescending(f => f, StringComparer.Ordinal).FirstOrDefault() : null;
            if (file is null)
                return [];
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var all = new List<string>();
            while (reader.ReadLine() is { } line)
                if (line.Length > 0)
                    all.Add(line);
            all.Reverse();
            return all.Take(lines).ToList();
        }
        catch (IOException)
        {
            return [];
        }
    }

    /// <summary>
    /// §2.7 «Soatni tuzatish» (oynadan, to'g'ridan terminalga — xizmat jarayoni shart emas): terminal soatiga agent (server bilan sinxron)
    /// vaqti yoziladi; oldingi/keyingi farq qaytadi, jurnalga yoziladi. <paramref name="terminalKey"/> null — faol (birinchi yoqilgan) terminal.
    /// </summary>
    public async Task<AgentClockFixResult> FixClockAsync(string? terminalKey = null, CancellationToken ct = default)
    {
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        var terminal = terminalKey is null ? store.Config.ActiveTerminal : store.Config.FindByKey(terminalKey);
        if (terminal is null)
            return new(AgentTerminalOutcome.UrlRequired);
        var password = store.Secrets.GetTerminalPassword(terminal.Key);
        if (string.IsNullOrEmpty(password))
            return new(AgentTerminalOutcome.PasswordRequired);
        try
        {
            using var client = _terminalClient(terminal.Url, password);
            var before = await client.GetTimeAsync(ct);
            var driftBefore = (int)Math.Round((before - _clock.GetUtcNow()).TotalSeconds);
            await client.SetTimeAsync(_clock.GetUtcNow().ToOffset(before.Offset), ct);
            var driftAfter = (int)Math.Round((await client.GetTimeAsync(ct) - _clock.GetUtcNow()).TotalSeconds);
            _log($"Terminal soati tuzatildi ({terminal.Name}, oynadan): farq {driftBefore:+#;-#;0} s → {driftAfter:+#;-#;0} s");
            Saved?.Invoke(); // sikl darhol yangi farqni o'lchaydi (holat)
            return new(AgentTerminalOutcome.Ok, driftBefore, driftAfter);
        }
        catch (Exception ex) when (ex is TerminalException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log($"Terminal soatini tuzatib bo'lmadi ({terminal.Name}): {ex.Message}");
            return new(AgentTerminalOutcome.Failed, Error: ex.Message);
        }
    }

    /// <summary>
    /// Bosqich 8: terminalni ro'yxatdan o'chiradi — paroli (agent.secrets); voqealar (outbox) qoladi. 0.3.5 F2: seriya kalitidagi kursor
    /// QOLADI — o'sha qurilma (seriya) qayta qo'shilsa davom etadi, 30 kunlik dastlabki import eski tanishlarni qayta yubormaydi. Manzil
    /// kalitidagi (seriya hali bilinmagan) kursor o'chadi — shu manzilga boshqa qurilma qo'yilsa, uning voqealari eski kursor tufayli o'tib ketmasin.
    /// </summary>
    public async Task RemoveTerminalAsync(string key, CancellationToken ct = default)
    {
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        var name = store.Config.FindByKey(key)?.Name ?? key;
        await store.SaveConfigAsync(c => c.WithoutTerminal(key), ct); // Save → Secrets.KeepOnly
        if (key.StartsWith("url:", StringComparison.Ordinal)) // TerminalConfig.KeyOf: seriya bilinmagan
            await store.RemoveCursorAsync(key, ct);
        Current = await SnapshotAsync(ct);
        _log($"Terminal ro'yxatdan o'chirildi: {name}");
        Saved?.Invoke();
    }

    /// <summary>
    /// Manzil/parol tekshiruvi; parol bo'sh bo'lsa saqlangani (<paramref name="existingKey"/> yoki shu manzildagi terminal kaliti) olinadi.
    /// Xato — faqat <c>Outcome</c>.
    /// </summary>
    private async Task<(string Url, string Password, AgentTerminalOutcome Outcome)> PrepareTerminalAsync(string? url, string? password, string? existingKey, CancellationToken ct)
    {
        var trimmed = url?.Trim() ?? "";
        if (trimmed.Length == 0 || !HikTerminalClient.IsValidUrl(trimmed))
            return ("", "", AgentTerminalOutcome.UrlRequired);
        if (!store.IsOpen)
            await store.OpenAsync(ct);
        var normalized = HikTerminalClient.NormalizeUrl(trimmed);
        var pass = password;
        if (string.IsNullOrEmpty(pass))
        {
            var key = existingKey ?? store.Config.Terminals.FirstOrDefault(t => t.Url == normalized)?.Key ?? TerminalConfig.KeyOf("", normalized);
            pass = store.Secrets.GetTerminalPassword(key);
        }
        if (string.IsNullOrEmpty(pass))
            return ("", "", AgentTerminalOutcome.PasswordRequired);
        return (normalized, pass, AgentTerminalOutcome.Ok);
    }
}
