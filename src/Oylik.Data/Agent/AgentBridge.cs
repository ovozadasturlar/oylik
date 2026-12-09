using System.Collections.Concurrent;
using System.Net;
using Oylik.Contracts;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;
using V2 = Oylik.Contracts.V2;

namespace Oylik.Data.Agent;

/// <summary>Agent sikli sozlamalari (Bosqich 5).</summary>
public sealed record AgentBridgeOptions
{
    /// <summary>Terminal so'rovi oralig'i.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Xodimlar turtkisiz ham shu oraliqda qayta tortiladi (xavfsizlik ritmi).</summary>
    public TimeSpan EmployeesSafetyInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Buyruqlar navbati (hub ulangan, Pending yo'q) — xavfsizlik ritmi; aks holda <see cref="Api.CommandPollInterval"/>.</summary>
    public TimeSpan CommandsSafetyInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Terminal holati hisoboti va foydalanuvchilar ro'yxati (import, yuz soni) oralig'i.</summary>
    public TimeSpan StatusInterval { get; init; } = Api.TerminalStatusInterval;

    /// <summary>Har pollda shuncha orqadagi voqealar qayta ko'riladi (kursor bo'yicha filtrlanadi).</summary>
    public TimeSpan EventsLookBack { get; init; } = TimeSpan.FromDays(2);

    /// <summary>
    /// 0.3.5 W: agent uzoq to'xtagan bo'lsa poll oynasi oxirgi muvaffaqiyatli polldan beri (+1 soat) kengayadi, lekin shundan oshmaydi
    /// (terminal xotirasi); oshsa — o'qiladigani o'qiladi, holatda va logda ochiq yozuv.
    /// </summary>
    public TimeSpan EventsMaxLookBack { get; init; } = TimeSpan.FromDays(35);

    /// <summary>W: oxirgi poll vaqti agent.db ga shu oraliqda yoziladi (har 10 s pollda emas); 1 soatlik zaxira buni qoplaydi.</summary>
    public TimeSpan PolledSaveInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>W: «N kun uzilish …» yozuvi terminal holatida (LastError) shuncha vaqt ko'rinadi.</summary>
    public TimeSpan GapNoticeDuration { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Yetkazilgan tanishlar shundan eski bo'lsa tozalanadi.</summary>
    public TimeSpan EventsRetention { get; init; } = TimeSpan.FromDays(3);

    /// <summary>Serverda xodimi topilmagan (Unknown) tanish shuncha vaqt outbox'da qayta yuborilishni kutadi, keyin tashlanadi.</summary>
    public TimeSpan UnknownTapRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary>Bitta buyruq uchun chegara (yuz olish ~40 s).</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>Terminal topilmasa tarmoq skanlari orasidagi eng qisqa / eng uzun pauza (2 baravardan oshadi).</summary>
    public TimeSpan DiscoverMinDelay { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan DiscoverMaxDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Terminal soati bilan farq shundan oshsa — holatda ogohlantirish (reja §2.7; tuzatish keyinroq).</summary>
    public TimeSpan ClockDriftWarning { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>0.3.5: mahalliy vaqt zonasi — dastlabki import oynasi kun boshidan (<see cref="AgentBridge"/>); null — Windows zonasi. Testlar uchun.</summary>
    public TimeZoneInfo? LocalZone { get; init; }

    public string AgentName { get; init; } = Environment.MachineName;
    public string AgentVersion { get; init; } = typeof(AgentBridge).Assembly.GetName().Version?.ToString(3) ?? "0";
}

/// <summary>Terminal → server xodim importi natijasi: yangi yaratilgan / serverda bor edi / o'tkazib yuborilgan.</summary>
public sealed record AgentImportSummary(int Added, int Existing, int Skipped);

/// <summary>Bitta tick natijasi (log va testlar uchun). <paramref name="EventsAdded"/>/<paramref name="EventsSent"/> — tanishlar (outbox'ga / serverga).</summary>
public sealed record AgentBridgeTick(
    bool TerminalConnected,
    int EmployeesPulled,
    int EmployeesWritten,
    int EventsAdded,
    int EventsSent,
    int CommandsRun,
    bool StatusReported,
    AgentImportSummary? Import,
    string? TerminalError,
    string? ServerError,
    int FacesImported = 0,
    int TerminalsConnected = 0,
    int TerminalsTotal = 0,
    int TapsUnknown = 0);

/// <summary>
/// Bosqich 8 (ko'p terminal, reja-agent-kopterminal.md §2–3): agentning asosiy sikli — Server ↔ Agent ↔ Terminal(lar). Sozlama agent.json
/// (<see cref="AgentStore.Config"/>), sirlar agent.secrets, holat/kesh agent.db. Har tick: xodimlar pull → buyruqlar (server v2 +
/// oynadan lokal) → BARCHA yoqilgan terminallar parallel: ulanish (seriya, IP qidiruv, soat farqi) → buyruqlar → xodimlar/yuzlar
/// (har terminal o'z belgilari) → foydalanuvchilar/import/yuz importi → voqealar → XOM TANISHLAR outbox'ga (Keldi/Ketdi qarori
/// serverda, rejim bo'yicha; sbros → Epoch) → serverga: PUT terminals (o'zgarganda) → status (v2 hammasi + v1 birinchisi) → taps
/// (Unknown — xodim kelgach qayta) → holat hisoboti → real-time. Xatolar tick'ni yiqitmaydi.
/// </summary>
/// <param name="serverFactory">Testlar uchun: holat → soxta server; null — <see cref="HttpAgentServer"/>.</param>
/// <param name="terminalFactory">Testlar uchun: (url, parol) → terminal mijozi; null — haqiqiy ISAPI.</param>
/// <param name="discover">Testlar uchun: (seriya, parol) → topilgan url; null — tarmoq skani.</param>
/// <param name="serverDiscovery">6.1: server LAN qidiruvi (lokal IP javob bermasa); null — qidirilmaydi (testlar).</param>
public sealed class AgentBridge(
    AgentStore store,
    TimeProvider? clock = null,
    AgentBridgeOptions? options = null,
    Func<AgentState, IAgentServer?>? serverFactory = null,
    Func<string, string, HikTerminalClient>? terminalFactory = null,
    Func<string, string, CancellationToken, Task<string?>>? discover = null,
    RealtimeChannel? realtime = null,
    Action<string>? log = null,
    Func<string, HttpClient?>? serverHttp = null,
    ServerDiscovery? serverDiscovery = null) : IDisposable
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly AgentBridgeOptions _options = options ?? new AgentBridgeOptions();
    private readonly Action<string> _log = log ?? (_ => { });
    private readonly RealtimeChannel _realtime = realtime ?? new RealtimeChannel(log: log);
    private readonly Func<string, string, HikTerminalClient> _terminalFactory =
        terminalFactory ?? ((url, pass) => new HikTerminalClient(url, "admin", pass));
    private readonly Func<string, string, CancellationToken, Task<string?>> _discover =
        discover ?? ((serial, pass, ct) => HikTerminalClient.DiscoverBySerialAsync(serial, "admin", pass, ct));

    private readonly object _wakeLock = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _hooked;

    private IAgentServer? _server;
    private string? _serverKey;
    /// <summary>6.1: haqiqiy ulanish (lokal → global, kimlik, qidiruv); soxta serverda null. Qayta yaratilganda eskisi Dispose.</summary>
    private ServerConnection? _connection;
    private bool _employeesDue = true;
    private bool _commandsDue = true;
    private DateTimeOffset _nextEmployeesAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextCommandsAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextStatusAt = DateTimeOffset.MinValue;
    private bool _pendingCommands;
    private string? _lastReportedError;
    private bool? _lastReportedOnline;
    private string? _syncError;
    private bool _awaitingConfirmLogged;
    /// <summary>Sikl o'zi agent.json ga yozmoqda (seriya, IP, rejim) — o'z yozuvi «sozlama o'zgardi» deb hisoblanmasin (parallel terminallar — sanagich).</summary>
    private int _ownConfigWrites;
    /// <summary>Oxirgi muvaffaqiyatli PUT terminals tarkibi — o'zgarmasa qayta yuborilmaydi.</summary>
    private string? _pushedTerminals;
    /// <summary>Shu jarayonda v2 holati yuborilgan seriyalar — taps faqat shulardan (server «avval status» deydi).</summary>
    private readonly HashSet<string> _statusPosted = [];
    private readonly ConcurrentDictionary<string, TerminalRuntime> _runtimes = new(StringComparer.Ordinal);
    private AgentStatus _status = AgentStatus.Initial;

    /// <summary>Har terminalning jarayon ichidagi holati (kalit — <see cref="TerminalConfig.Key"/>).</summary>
    private sealed class TerminalRuntime
    {
        public bool InitialImported;
        public bool InitialPostponedLogged;
        public TimeSpan DiscoverDelay;
        public DateTimeOffset NextDiscover = DateTimeOffset.MinValue;
        public DateTimeOffset NextStatusAt = DateTimeOffset.MinValue;
        public DateTimeOffset? LastPollAt;
        public DateTimeOffset? LastSeenAt;
        public bool Connected;
        public string? Error;
        public TerminalInfo? Info;
        public int UserCount;
        public List<int> FacedTabels = [];
        public bool? RequireConfirm;
        /// <summary>Jarayonda agent.json rejimi terminalga bir marta qo'llandi (keyin faqat farq bo'lsa).</summary>
        public bool ModeApplied;
        /// <summary>W: «N kun uzilish — … o'qilmadi» (terminal holatida <see cref="GapNoticeUntil"/> gacha).</summary>
        public string? GapNotice;
        public DateTimeOffset GapNoticeUntil;
        /// <summary>G6-lite: terminaldagi boshqa odam (xodim Id → o'zgarish kaliti) — tegilmadi; holat oralig'ida qayta tekshiriladi.</summary>
        public readonly Dictionary<Guid, string> Conflicts = [];
        public DateTimeOffset ConflictsCheckedAt = DateTimeOffset.MinValue;
        /// <summary>G6-lite: «tabel 1, 12: terminaldagi ism boshqa — tegilmadi» (terminal holatida).</summary>
        public string? ConflictNotice;
        /// <summary>G6-lite: yuz importi (3d) boshqa odam deb o'tkazgan tabellar — keyingi 3d gacha ogohlantirishda.</summary>
        public List<int> FaceImportConflicts = [];
        public int? ClockDriftSec;
        public bool DriftWarned;
        /// <summary>Avtomatik tuzatish qachon bo'ldi (kuniga bir marta).</summary>
        public DateTimeOffset? ClockFixedAt;
    }

    /// <summary>Bitta terminalning tick natijasi.</summary>
    private sealed record TerminalOutcome(TerminalConfig Terminal, bool Connected, string? Error, TerminalInfo? Info, int Written, int TapsAdded,
        int FacesImported, AgentImportSummary? Import, string? ServerError);

    /// <summary>Buyruq bajarilishi (bir nechta terminalda bo'lishi mumkin): natija va xatolar.</summary>
    private sealed class CommandRun(TerminalCommandDto command, bool local)
    {
        public TerminalCommandDto Command { get; } = command;
        public bool Local { get; } = local;
        public ConcurrentBag<string> Errors { get; } = [];
        public string? Result { get; set; }
        public int Runs;
    }

    public AgentStore Store => store;
    public AgentBridgeOptions Options => _options;
    public RealtimeChannel Realtime => _realtime;

    /// <summary>6.1: joriy server ulanishi (testlar/holat uchun); soxta server yoki sozlanmagan — null.</summary>
    public ServerConnection? Connection => _connection;

    /// <summary>Oxirgi tick holati (o'zgarmas; istalgan oqimdan).</summary>
    public AgentStatus Status => Volatile.Read(ref _status);

    /// <summary>Har tick'dan keyin (agent oqimida) — tray shu orqali yangilanadi.</summary>
    public event Action<AgentStatus>? StatusChanged;

    /// <summary><see cref="RunAsync"/> siklida har muvaffaqiyatli tick natijasi (testlar: hodisa bilan kutish, poll'siz).</summary>
    public event Action<AgentBridgeTick>? TickCompleted;

    /// <summary>Keyingi xodimlar pull / buyruqlar so'rovi qachon (testlar).</summary>
    public DateTimeOffset NextEmployeesAt => _nextEmployeesAt;
    public DateTimeOffset NextCommandsAt => _nextCommandsAt;
    public DateTimeOffset NextStatusAt => _nextStatusAt;

    /// <summary>Boshqa oqimdan: pauzani uzib darhol tick (sozlama saqlandi, turtki keldi).</summary>
    public void Wake()
    {
        TaskCompletionSource wake;
        lock (_wakeLock)
        {
            wake = _wake;
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        wake.TrySetResult();
    }

    /// <summary>Bazani ochadi va hodisalarni ulaydi.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await store.OpenAsync(ct);
        if (_hooked)
            return;
        _hooked = true;
        store.StateChanged += () =>
        {
            if (Volatile.Read(ref _ownConfigWrites) > 0)
                return;
            _employeesDue = true;
            _commandsDue = true;
            _nextStatusAt = DateTimeOffset.MinValue;
            foreach (var rt in _runtimes.Values)
                rt.NextStatusAt = DateTimeOffset.MinValue;
            Wake();
        };
        store.ConfigFailed += _ => Wake(); // agent.json xato — holatda ko'rinsin (oxirgi to'g'ri sozlama bilan davom)
        _realtime.Nudged += n =>
        {
            switch (n.Topic)
            {
                case SyncTopic.Employees:
                    _employeesDue = true;
                    break;
                case SyncTopic.Commands:
                    _commandsDue = true;
                    break;
                case SyncTopic.All:
                    _employeesDue = true;
                    _commandsDue = true;
                    break;
                default:
                    return; // voqealar/qurilmalar/terminal holati — agentga kerak emas
            }
            Wake();
        };
        _realtime.StateChanged += (_, to) =>
        {
            // Hub ulandi (birinchi marta ham, uzilishdan keyin ham) — catch-up: uzilish paytidagi turtkilar yo'qolgan.
            if (to == RealtimeState.Connected)
            {
                _employeesDue = true;
                _commandsDue = true;
                Wake();
            }
        };
    }

    private static bool IsNetworkError(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or ServerException or System.Text.Json.JsonException or System.Net.Sockets.SocketException
            or ServerIdentityException; // 6.1: manzil boshqa serverga tegishli — kalit yuborilmadi; holatda ko'rinadi, keyingi tick'da qayta

    private static bool IsTerminalError(Exception ex) => ex is TerminalException or HttpRequestException or TaskCanceledException;

    /// <summary>
    /// 0.3.4 A4: 401 — kalit bekor qilingan (shu kompyuter qaytadan ulangan yoki kalit o'chirilgan): xom «401 Unauthorized» o'rniga nima
    /// qilish kerakligi.
    /// </summary>
    internal const string RevokedKeyError = "Server kaliti bekor qilingan — Sozlamalar → Server: asosiy kompyuterda «Agent uchun kod» olib qaytadan ulaning";

    private static string ServerErrorText(Exception ex) => ex is ServerException { Status: HttpStatusCode.Unauthorized } ? RevokedKeyError : ex.Message;

    /// <summary>A4: kalit tick boshidagidan farq qiladimi (tray boshqa jarayonda yozgan bo'lsa ham — sirlar qayta o'qiladi).</summary>
    private bool KeyChangedSince(string tickKey)
    {
        store.Secrets.Reload();
        return ServerKey() != tickKey;
    }

    private string ServerKey() => $"{store.Config.Server.LocalUrl}|{store.Config.Server.GlobalUrl}|{store.Secrets.ServerApiKey}";

    /// <summary>Siklning o'z agent.json yozuvi (seriya aniqlandi, IP almashdi, rejim buyrug'i) — StateChanged qayta ishga tushirmaydi.</summary>
    private async Task<AgentConfig> SaveOwnConfigAsync(Func<AgentConfig, AgentConfig> change, CancellationToken ct)
    {
        Interlocked.Increment(ref _ownConfigWrites);
        try
        {
            return await store.SaveConfigAsync(change, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _ownConfigWrites);
        }
    }

    private IAgentServer? EnsureServer(AgentState s)
    {
        if (!store.ServerConfigured)
        {
            _server = null;
            _serverKey = null;
            _connection?.Dispose(); // server bekor (boshqa serverga o'tish / kalit o'chdi) — fon taymeri qolmasin
            _connection = null;
            _pushedTerminals = null;
            _statusPosted.Clear();
            return null;
        }
        var key = ServerKey();
        if (_server is not null && _serverKey == key)
            return _server;
        var apiKey = store.Secrets.ServerApiKey!;
        // G5: 503 + Retry-After — serverga urinish sarlavhadagi vaqtgacha (≤ 5 daqiqa) suriladi; yangi server/kalit — pauzasiz.
        _server = new PausingAgentServer(serverFactory?.Invoke(s) ?? new HttpAgentServer(CreateConnection(apiKey)), _clock, _log);
        _serverKey = key;
        _employeesDue = true;
        _commandsDue = true;
        _pushedTerminals = null; // yangi server/kalit — ro'yxat va holat qaytadan
        _statusPosted.Clear();
        return _server;
    }

    /// <summary>
    /// 6.1: lokal (asosiy) → global (zaxira) ulanish: eslab qolingan server ID bilan (boshqa ID'li manzilga kalit ketmaydi), birinchi
    /// ID agent.db ga yoziladi, LAN qidiruvi lokal manzilni yangilasa — agent.json ga; yo'l almashsa hub keyingi tick'da tirik manzil
    /// bilan qayta quriladi. Eski ulanish Dispose (fon taymeri qolmasin).
    /// </summary>
    private ServerConnection CreateConnection(string apiKey)
    {
        _connection?.Dispose();
        var server = store.Config.Server;
        var connection = new ServerConnection(server.LocalUrl, server.GlobalUrl, apiKey, _clock, serverHttp, new ServerConnectionOptions
        {
            KnownServerId = store.State.ServerId,
            OnServerIdLearned = async id =>
            {
                await store.UpdateCursorAsync(st => st.ServerId = id);
                _log($"Server ID eslab qolindi: {id}");
            },
            OnLocalUrlFound = async url =>
            {
                await SaveOwnConfigAsync(c => c.WithServer(url, c.Server.GlobalUrl), CancellationToken.None); // agent.json ga
                _serverKey = ServerKey(); // o'sha ulanish davom etadi — qayta qurilmaydi
                _log($"Server lokal manzili topildi: {url}");
            },
            Discovery = serverDiscovery,
            Log = _log,
        });
        connection.RouteChanged += _ => Wake(); // tirik manzil almashdi — hub keyingi tick'da qayta quriladi
        _connection = connection;
        return connection;
    }

    private TerminalRuntime RuntimeOf(string key) => _runtimes.GetOrAdd(key, _ => new TerminalRuntime { DiscoverDelay = _options.DiscoverMinDelay });

    /// <summary>Bitta tick. Tarmoq/terminal xatolari natijada qaytadi (otilmaydi).</summary>
    public async Task<AgentBridgeTick> TickAsync(CancellationToken ct = default)
    {
        if (!_hooked)
            await InitializeAsync(ct);
        await store.RefreshAsync(ct); // §4: tray (boshqa jarayon) agent.db/agent.secrets ga yozgan bo'lishi mumkin
        var s = store.State;
        var now = _clock.GetUtcNow();
        string? serverError = null;
        var pulled = 0;
        var commandsRun = 0;
        var sent = 0;
        var unknownTaps = 0;
        var statusReported = false;

        var server = EnsureServer(s);
        var tickKey = server is null ? null : _serverKey; // A4: shu tick qaysi kalit bilan
        if (store.Secrets.ServerApiKeyUnreadable)
            serverError = "Server kaliti shu kompyuterda ochilmadi (agent.secrets boshqa kompyuterdan) — qaytadan ulaning";

        // 1. Xodimlar pull (turtki yoki xavfsizlik ritmi).
        if (server is not null && (_employeesDue || now >= _nextEmployeesAt))
        {
            try
            {
                var remote = await server.GetEmployeesAsync(s.EmployeesSyncedAt, ct);
                pulled = await store.UpsertEmployeesAsync(remote, ct);
                var cursor = remote.Count > 0 ? remote.Max(e => e.UpdatedAt) : (DateTimeOffset?)null;
                await store.UpdateCursorAsync(st =>
                {
                    if (cursor is { } c && (st.EmployeesSyncedAt is not { } prev || c > prev))
                        st.EmployeesSyncedAt = c;
                    st.LastSyncAt = now;
                }, ct);
                _employeesDue = false;
                _nextEmployeesAt = now + _options.EmployeesSafetyInterval;
                if (pulled > 0)
                    _log($"Serverdan {pulled} xodim yangilandi");
            }
            catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
            {
                serverError = ServerErrorText(ex);
            }
        }

        // 2. Buyruqlar: oynadan lokal (baza navbati) + serverdan (v2 yo'l, v1 DTO; desktopdan faqat UploadFace, eski buyruqlar birinchi terminalga).
        var runs = new List<CommandRun>();
        foreach (var c in await store.GetPendingLocalCommandsAsync(ct))
            runs.Add(new CommandRun(new TerminalCommandDto(c.Id, c.Type, c.EmployeeId, TerminalCommandStatus.Running, c.ReceivedAt), local: true) { Result = c.TerminalKey });
        if (server is not null && serverError is null && (_commandsDue || now >= _nextCommandsAt))
        {
            try
            {
                foreach (var c in await server.GetPendingCommandsAsync(ct))
                {
                    if (c.TargetAgentId is { } target && s.AgentId is { } me && target != me)
                        continue; // boshqa agentga mo'ljallangan
                    if (!await store.IsCommandDoneAsync(c.Id, ct))
                    {
                        await store.LogCommandAsync(new AgentCommandLog { Id = c.Id, Type = c.Type, EmployeeId = c.EmployeeId, ReceivedAt = now }, ct);
                        runs.Add(new CommandRun(c, local: false));
                    }
                }
                _commandsDue = false;
                _pendingCommands = runs.Any(r => !r.Local);
            }
            catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
            {
                serverError = ServerErrorText(ex);
            }
            _nextCommandsAt = now + (_pendingCommands || _realtime.State != RealtimeState.Connected ? Api.CommandPollInterval : _options.CommandsSafetyInterval);
        }

        // 3. Terminallar — agent.json dagi barcha yoqilganlar, parallel.
        s = store.State; // 1-qadam LastSyncAt'ni yangilagan bo'lishi mumkin
        var config = store.Config;
        var enabled = config.Terminals.Where(t => t.Enabled).ToList();
        var active = enabled.FirstOrDefault();
        var employees = await store.GetEmployeesAsync(ct);
        // §0.2: serverdan xodimlar tortilgan va 0 ta — Kompyuter ID xato bo'lishi mumkin: terminaldan import «Davom et» tasdig'igacha to'xtaydi.
        var awaitingConfirm = employees.Count == 0 && s.LastSyncAt is not null && !s.ImportConfirmed;
        if (awaitingConfirm && !_awaitingConfirmLogged)
            _log("Bu o'rnatmada xodim yo'q — Kompyuter ID to'g'rimi? Terminaldan import Sozlamalarda «Davom et» bosilguncha kutadi");
        _awaitingConfirmLogged = awaitingConfirm;

        // Buyruq → terminal(lar): lokal — ko'rsatilgan/faol; UploadFace — hammasiga; eski desktop buyruqlari — birinchisiga.
        var assignments = new Dictionary<string, List<CommandRun>>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            IEnumerable<TerminalConfig> targets = run.Local
                ? enabled.Where(t => t.Key == (run.Result ?? active?.Key)).Take(1)
                : run.Command.Type == TerminalCommandType.UploadFace ? enabled : enabled.Take(1);
            run.Result = null; // TerminalKey vaqtincha Result'da edi
            var any = false;
            foreach (var t in targets)
            {
                any = true;
                (assignments.TryGetValue(t.Key, out var list) ? list : assignments[t.Key] = []).Add(run);
            }
            if (!any)
                run.Errors.Add(enabled.Count == 0 ? "Terminal o'chiq (agent sozlamasi)" : "Terminal ro'yxatda yo'q");
        }

        var outcomes = await Task.WhenAll(enabled.Select(t => ProcessTerminalAsync(t, server, serverError, s, employees, awaitingConfirm,
            assignments.GetValueOrDefault(t.Key) ?? [], now, ct)));
        enabled = outcomes.Select(o => o.Terminal).ToList(); // seriya aniqlangan bo'lsa kalit o'zgargan — yangilangan sozlamalar
        active = enabled.FirstOrDefault();
        var terminalError = outcomes.Select(o => o.Error).FirstOrDefault(e => e is not null);
        serverError ??= outcomes.Select(o => o.ServerError).FirstOrDefault(e => e is not null);
        var written = outcomes.Sum(o => o.Written);
        var added = outcomes.Sum(o => o.TapsAdded);
        var facesImported = outcomes.Sum(o => o.FacesImported);
        var import = outcomes.Select(o => o.Import).FirstOrDefault(i => i is not null);
        var connectedCount = outcomes.Count(o => o.Connected);
        if (enabled.Count == 0 && config.Terminals.Count > 0)
            terminalError = null; // hammasi o'chiq — xato emas

        // 3e. Buyruq natijalari — har buyruq bir marta (lokal: baza; server: POST result).
        foreach (var run in runs)
        {
            var error = run.Errors.FirstOrDefault();
            var finished = _clock.GetUtcNow();
            try
            {
                if (run.Local && run.Command.Type == TerminalCommandType.CaptureFace && error is null && run.Result is not null
                    && run.Command.EmployeeId is { } employeeId && server is not null)
                    await server.PutFaceAsync(employeeId, Convert.FromBase64String(run.Result), ct); // oynadan olingan yuz serverga ham
                if (!run.Local)
                {
                    if (server is null)
                        continue; // server yo'q — natija keyingi tick'da emas, buyruq qayta olinmaydi (Running) — log bilan
                    await server.PostCommandResultAsync(run.Command.Id, new TerminalCommandResultRequest(error, run.Result), ct);
                }
                await store.LogCommandAsync(new AgentCommandLog
                {
                    Id = run.Command.Id, Type = run.Command.Type, EmployeeId = run.Command.EmployeeId, ReceivedAt = run.Command.CreatedAt, FinishedAt = finished,
                    Done = error is null, Error = error, Local = run.Local, ResultBase64 = run.Local && run.Command.Type == TerminalCommandType.CaptureFace ? run.Result : null,
                }, ct);
                commandsRun++;
                _log(error is null ? $"Buyruq bajarildi: {run.Command.Type}{(run.Local ? " (oynadan)" : "")}" : $"Buyruq xato: {run.Command.Type} — {error}");
            }
            catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
            {
                serverError = ServerErrorText(ex);
            }
        }
        _pendingCommands = false;

        // 4. Serverga: PUT terminals (o'zgarganda) → status v2 (hammasi) + v1 (birinchisi, o'tish davri) → taps.
        if (server is not null && serverError is null)
        {
            try
            {
                var dtos = AgentAttendance.ToTerminalDtos(store.Config, serial => _runtimes.Values.FirstOrDefault(r => r.Info?.SerialNumber == serial)?.Info);
                var signature = string.Join("|", dtos.Select(d => $"{d.Serial};{d.Name};{d.Mode};{d.Enabled};{d.Model};{d.Firmware};{d.LastIp}"));
                if (dtos.Count > 0 && signature != _pushedTerminals)
                {
                    var views = await server.PutTerminalsAsync(dtos, ct);
                    _pushedTerminals = signature;
                    _log($"Serverga terminallar ro'yxati yuborildi: {dtos.Count} ta");
                    foreach (var v in views.Where(v => v.OwnerAgentId is { } o && s.AgentId is { } me && o != me))
                        _log($"Terminal {v.Config.Serial} boshqa agentga biriktirilgan ({v.OwnerAgentName})");
                }
                if (_pushedTerminals is not null)
                {
                    var statuses = store.Config.Terminals.Where(t => t.Serial.Length > 0 && dtos.Any(d => d.Serial == t.Serial)).Select(t =>
                    {
                        var rt = RuntimeOf(t.Key);
                        return new V2.TerminalStatusV2Dto(t.Serial, t.Enabled && rt.Connected, rt.LastSeenAt, t.Enabled ? LastErrorOf(rt, now) : "o'chiq (agent sozlamasi)",
                            rt.UserCount, rt.FacedTabels.Count, rt.ClockDriftSec, AgentAttendance.DeviceId(t.Serial));
                    }).ToList();
                    if (statuses.Count > 0)
                    {
                        await server.PostTerminalStatusAsync(statuses, ct);
                        foreach (var st in statuses)
                            _statusPosted.Add(st.Serial);
                    }
                }
            }
            catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
            {
                serverError = ServerErrorText(ex);
                if (ex is ServerException { Status: HttpStatusCode.Conflict })
                    _log($"Terminal boshqa agentga biriktirilgan — {ex.Message}");
            }
        }

        // 4b. Xom tanishlar → server (faqat holati yuborilgan terminallar; Unknown — xodim keshda paydo bo'lgach).
        if (server is not null && serverError is null)
        {
            try
            {
                var knownTabels = (await store.GetEmployeesAsync(ct)).Where(e => e.TabelNo > 0)
                    .Select(e => e.TabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
                for (var round = 0; round < 10; round++)
                {
                    var pending = (await store.GetUnsentTapsAsync(Api.MaxEventsPageSize * 2, ct))
                        .Where(t => _statusPosted.Contains(t.TerminalSerial) && (t.Outcome != TapOutcome.Unknown || knownTabels.Contains(t.EmployeeNo)))
                        .Take(Api.MaxEventsPageSize).ToList();
                    if (pending.Count == 0)
                        break;
                    var response = await server.PostTapsAsync(pending.Select(AgentAttendance.ToTapDto).ToList(), ct);
                    var results = pending.Select(t => (t, Outcome: response.Accepted.Contains(t.SerialNo) ? TapOutcome.Accepted
                        : response.Duplicate.Contains(t.SerialNo) ? TapOutcome.Duplicate
                        : response.Skipped.Contains(t.SerialNo) ? TapOutcome.Skipped
                        : TapOutcome.Unknown)).ToList();
                    await store.MarkTapsAsync(results, now, ct);
                    var delivered = results.Count(r => r.Outcome != TapOutcome.Unknown);
                    sent += delivered;
                    unknownTaps += results.Count - delivered;
                    if (delivered == 0)
                        break; // hammasi Unknown — xodim kelgach qayta
                }
                if (sent > 0)
                {
                    _log($"Serverga {sent} tanish yuborildi{(unknownTaps > 0 ? $", {unknownTaps} ta noma'lum tabel (import kutilmoqda)" : "")}");
                    await store.UpdateCursorAsync(st => st.LastSyncAt = now, ct);
                }
                else if (unknownTaps > 0)
                    _log($"Serverda yo'q tabel tanishlari: {unknownTaps} (xodim importidan keyin qayta yuboriladi)");
                await store.PruneTapsAsync(now - _options.EventsRetention, now - _options.UnknownTapRetention, ct);
            }
            catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
            {
                serverError = ServerErrorText(ex);
            }
        }

        // 5. v1 terminal holati hisoboti (o'tish davri: eski desktop paneli, AgentId) — birinchi yoqilgan terminal.
        if (server is not null && serverError is null)
        {
            var first = active;
            var rt = first is null ? null : RuntimeOf(first.Key);
            var online = rt?.Connected ?? false;
            var changed = _lastReportedOnline != online || _lastReportedError != terminalError;
            if (changed || now >= _nextStatusAt)
            {
                try
                {
                    var reported = await server.PutTerminalStatusAsync(new TerminalStatusDto(
                        online, rt?.Info?.SerialNumber ?? first?.Serial, first?.Url, rt?.Info?.Model, terminalError,
                        rt?.LastPollAt, rt?.UserCount ?? 0, rt?.FacedTabels ?? [], _options.AgentName, _options.AgentVersion,
                        RequireConfirm: online ? rt?.RequireConfirm : null), ct);
                    statusReported = true;
                    _lastReportedOnline = online;
                    _lastReportedError = terminalError;
                    _nextStatusAt = now + _options.StatusInterval;
                    await store.UpdateCursorAsync(st =>
                    {
                        st.LastStatusReportAt = now;
                        if (reported?.AgentId is { } agentId)
                            st.AgentId = agentId; // server bergan agent Id — buyruq manzili uchun
                    }, ct);
                }
                catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
                {
                    serverError = ServerErrorText(ex);
                }
            }
        }
        else if (now >= _nextStatusAt)
            _nextStatusAt = now + _options.StatusInterval;

        // 6. Real-time kanal: server javob berdi — hub ochiq; sozlanmagan — yopiq.
        if (serverError is not null && tickKey is not null && KeyChangedSince(tickKey))
        {
            // A4: tick davomida qaytadan ulanildi (server eski kalitni bekor qiladi) — eski kalit bilan olingan xato (401) eskirgan:
            // ko'rsatilmaydi, keyingi tick (Sozlamalar saqlagach darhol) yangi kalit bilan.
            _log($"Tick davomida server kaliti almashdi — eski kalit xatosi e'tiborsiz: {serverError}");
            serverError = null;
        }
        _syncError = serverError;
        s = store.State;
        if (server is null)
            await _realtime.EnsureAsync(null, null, enabled: false, ct);
        else if (serverError is null)
            await _realtime.EnsureAsync(server.HubBaseUrl, store.Secrets.ServerApiKey, s.RealtimeEnabled, ct);

        await PublishStatusAsync(s, enabled, terminalError, ct);
        return new AgentBridgeTick(connectedCount > 0 && connectedCount == enabled.Count, pulled, written, added, sent, commandsRun, statusReported, import,
            terminalError, serverError, facesImported, connectedCount, enabled.Count, unknownTaps);
    }

    /// <summary>Bitta terminal: ulanish → buyruqlar → xodimlar/yuzlar (o'z belgilari) → ro'yxat/import → voqealar → tanishlar.</summary>
    private async Task<TerminalOutcome> ProcessTerminalAsync(TerminalConfig terminal, IAgentServer? server, string? serverErrorIn, AgentState s,
        List<AgentEmployee> employees, bool awaitingConfirm, List<CommandRun> commands, DateTimeOffset now, CancellationToken ct)
    {
        var rt = RuntimeOf(terminal.Key);
        string? serverError = null;
        var written = 0;
        var added = 0;
        var facesImported = 0;
        AgentImportSummary? import = null;
        var password = store.Secrets.GetTerminalPassword(terminal.Key);
        if (string.IsNullOrEmpty(password))
        {
            rt.Connected = false;
            rt.Error = $"Terminal paroli kiritilmagan ({terminal.Name})";
            foreach (var run in commands)
                run.Errors.Add($"Terminal ulanmagan: {rt.Error}");
            return new TerminalOutcome(terminal, false, rt.Error, null, 0, 0, 0, null, null);
        }
        HikTerminalClient? client = null;
        try
        {
            TerminalInfo? info;
            (client, info, terminal) = await AcquireAsync(terminal, password, rt, ct);
            if (client is null)
            {
                rt.Connected = false;
                rt.Error = $"Terminal topilmadi ({terminal.Name})";
                foreach (var run in commands)
                    run.Errors.Add($"Terminal ulanmagan: {rt.Error}");
                return new TerminalOutcome(terminal, false, rt.Error, null, 0, 0, 0, null, null);
            }
            rt.Connected = true;
            rt.Error = null;
            rt.Info = info;
            rt.LastSeenAt = now;
            var serial = info!.SerialNumber;
            var key = terminal.Key;
            var cursorRow = await store.GetCursorRowAsync(key, ct);
            var cursor = cursorRow?.LastSerialNo ?? 0;
            var initial = cursor == 0 && !rt.InitialImported;
            if (employees.Count == 0 || initial)
                employees = await store.GetEmployeesAsync(ct);

            // 3a. Buyruqlar — shu terminalga tegishlilari.
            foreach (var run in commands)
            {
                var (result, error) = await RunCommandAsync(server, client, key, run.Command, employees, ct);
                Interlocked.Increment(ref run.Runs);
                if (error is not null)
                    run.Errors.Add($"{terminal.Name}: {error}");
                else if (result is not null)
                    run.Result = result;
                if (error is null && run.Command.Type is TerminalCommandType.PushAll or TerminalCommandType.WipeUsers or TerminalCommandType.DeleteUser)
                    employees = await store.GetEmployeesAsync(ct);
            }

            // 3b. Xodimlar → terminal (har terminal o'z belgilari): yangi/o'zgargan — yoziladi, nofaol — o'chiriladi, yuz — serverdan.
            var marks = await store.GetTerminalMarksAsync(key, ct);
            var pending = employees.Where(e => e.TabelNo > 0).Select(e => (Employee: e, Mark: marks.GetValueOrDefault(e.Id)))
                .Where(x => NeedsWrite(x.Employee, x.Mark) || NeedsFace(x.Employee, x.Mark)).ToList();
            // Yozuv bor — terminal foydalanuvchilari shu tick'da bir marta o'qiladi (har xodimga alohida so'rov emas):
            // F6 — birinchi yozuvda yuzi borlarning yuzi ustiga yozilmaydi; G6-lite — terminaldagi boshqa odamning (boshqa ism, yuzli)
            // yozuvi jim buzilmaydi. Faqat ma'lum (o'zgarmagan) to'qnashuvlar qolgan bo'lsa — holat oralig'igacha qayta o'qilmaydi.
            var recheck = now >= rt.ConflictsCheckedAt + _options.StatusInterval;
            var listed = pending.Any(x => recheck || rt.Conflicts.GetValueOrDefault(x.Employee.Id) != ConflictKey(x.Employee))
                ? await client.ListUsersAsync(ct)
                : null;
            var onTerminal = listed is null ? null : ByTabel(listed);
            IReadOnlySet<int>? terminalFaced = listed is null ? null : FacedTabels(listed).ToHashSet();
            if (onTerminal is not null)
            {
                rt.Conflicts.Clear();
                rt.ConflictsCheckedAt = now;
            }
            var foreign = new List<int>();
            var renamed = new List<AgentEmployee>();
            foreach (var (e, mark) in pending)
            {
                if (onTerminal is null ? rt.Conflicts.ContainsKey(e.Id) : IsForeign(e, mark, onTerminal.GetValueOrDefault(e.TabelNo)))
                {
                    rt.Conflicts[e.Id] = ConflictKey(e);
                    foreign.Add(e.TabelNo); // yozilmaydi, o'chirilmaydi, yuzi ham — admin hal qiladi (yoki PushAll)
                    continue;
                }
                try
                {
                    if (await WriteEmployeeAsync(client, server, key, e, mark, ct, terminalFaced))
                    {
                        written++;
                        if (e.IsActive)
                            renamed.Add(e);
                    }
                }
                catch (TerminalException ex)
                {
                    _log($"Terminalga yozib bo'lmadi ({terminal.Name}, tabel {e.TabelNo}): {ex.Message}");
                }
                catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
                {
                    serverError = ServerErrorText(ex); // yuzni serverdan olib bo'lmadi — keyingi tick
                }
            }
            if (written > 0)
                _log($"Terminalga yozildi ({terminal.Name}): {written} xodim");
            await ReadBackNamesAsync(client, key, renamed, terminal.Name, ct);

            // 3d. Foydalanuvchilar ro'yxati (holat: yuz soni) + import + yuz importi — holat oralig'ida bir; voqealardan OLDIN.
            if (initial || now >= rt.NextStatusAt)
            {
                rt.RequireConfirm = await client.IsManualModeAsync(ct);
                if (!rt.ModeApplied || rt.RequireConfirm != terminal.RequireConfirm)
                {
                    rt.ModeApplied = true;
                    // agent.json rejimi terminalga (qo'lda tahrir/boshqa agent o'zgartirgan): button → tugmalar, aks holda tugmasiz
                    await client.SetAttendanceModeAsync(terminal.RequireConfirm, ct);
                    await client.SetAttendanceKeysAsync(terminal.RequireConfirm, ct);
                    rt.RequireConfirm = terminal.RequireConfirm;
                    _log($"Terminal rejimi qo'llandi ({terminal.Name}): {TerminalModes.Code(terminal.Mode)}");
                }
                var users = await client.ListUsersAsync(ct);
                rt.UserCount = users.Count;
                rt.FacedTabels = FacedTabels(users).Order().ToList();
                rt.NextStatusAt = now + _options.StatusInterval;
                if (server is not null && serverErrorIn is null && serverError is null && !awaitingConfirm)
                {
                    try
                    {
                        import = await ImportAsync(server, key, users, employees, now, terminal.Name, ct);
                        if (import is { Added: > 0 })
                            employees = await store.GetEmployeesAsync(ct);
                        var faceForeign = new List<int>();
                        facesImported = await ImportFacesAsync(server, client, key, users, employees, terminal.Name, faceForeign, ct);
                        rt.FaceImportConflicts = faceForeign;
                    }
                    catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
                    {
                        serverError = ServerErrorText(ex);
                    }
                }
            }

            // G6-lite: ochiq ogohlantirish — yozuv (3b) va yuz importi (3d, oraliqda bir) to'qnashuvlari birga, ismsiz.
            foreign.AddRange(rt.FaceImportConflicts);
            var notice = foreign.Count == 0 ? null : ForeignNotice(foreign);
            if (notice != rt.ConflictNotice && notice is not null)
                _log($"Terminal ({terminal.Name}): {notice}");
            rt.ConflictNotice = notice;

            // 3c. Voqealar → xom tanishlar (qaror serverda). Dastlabki import (kursor 0) — agent.json initialLookBackDays, faqat server bilan.
            if (awaitingConfirm)
            {
                // Tanishlar ham kutadi — Kompyuter ID tasdiqlanmagan o'rnatmaga yuborilmasin.
            }
            else if (initial && (server is null || serverErrorIn is not null))
            {
                if (!rt.InitialPostponedLogged)
                    _log($"Terminaldan dastlabki import keyinga qoldirildi ({terminal.Name}) — server yo'q");
                rt.InitialPostponedLogged = true;
            }
            else
            {
                var days = store.Config.InitialLookBackDays;
                var lookBack = initial && days > 0 ? InitialLookBack(now, days) : _options.EventsLookBack;
                if (!initial)
                    lookBack = CatchUpLookBack(terminal, rt, cursorRow, now, lookBack);
                var recent = await client.FetchFaceEventsAsync(now - lookBack, now.AddMinutes(1), 0, ct);
                var maxRecent = recent.Count > 0 ? recent.Max(e => e.SerialNo) : 0;
                if (!initial && recent.Count > 0 && maxRecent < cursor)
                {
                    // §2.6: terminal tarixi tozalangan — SerialNo qaytadan; kalitda OccurredAt bor — eski bilan to'qnashmaydi.
                    var epoch = await store.ResetCursorEpochAsync(key, ct);
                    _log($"Terminal tarixi tozalangan ({terminal.Name}): kursor 0, epoch {epoch}");
                    cursor = 0;
                }
                if (initial && days <= 0)
                {
                    // §0.3: N=0 — tarix olinmaydi, kursor joriy oxirgi SerialNo'ga.
                    if (maxRecent > cursor)
                        await store.AddTapsAsync([], key, maxRecent, ct);
                    rt.InitialImported = true;
                    _log($"Dastlabki import o'tkazib yuborildi ({terminal.Name}): kursor {maxRecent}");
                }
                else
                {
                    var fresh = recent.Where(e => e.SerialNo > cursor).OrderBy(e => e.SerialNo).ToList();
                    var taps = fresh.Select(e => AgentAttendance.ToTap(e, serial, now)).ToList();
                    if (taps.Count > 0)
                        added = await store.AddTapsAsync(taps, key, fresh[^1].SerialNo, ct);
                    if (initial)
                    {
                        rt.InitialImported = true;
                        _log($"Terminaldan dastlabki import ({terminal.Name}): {added} tanish ({days} kun)");
                    }
                    else if (added > 0)
                        _log($"Terminaldan {added} yangi tanish ({terminal.Name})");
                }
                rt.LastPollAt = now;
                // W: tanishlar saqlangach — oxirgi muvaffaqiyatli poll (keyingi ishga tushishda oyna shundan beri).
                if ((cursorRow is not null || added > 0) && (cursorRow?.PolledAt is not { } saved || now - saved >= _options.PolledSaveInterval))
                    await store.MarkPolledAsync(key, now, ct);
            }
            return new TerminalOutcome(terminal, true, null, info, written, added, facesImported, import, serverError);
        }
        catch (Exception ex) when (IsTerminalError(ex) && !ct.IsCancellationRequested)
        {
            rt.Connected = false;
            rt.Error = $"{terminal.Name}: {ex.Message}";
            foreach (var run in commands.Where(r => r.Runs == 0))
                run.Errors.Add($"Terminal ulanmagan: {rt.Error}");
            return new TerminalOutcome(terminal, false, rt.Error, rt.Info, written, added, facesImported, import, serverError);
        }
        finally
        {
            client?.Dispose();
        }
    }

    /// <summary>
    /// 0.3.5 W: oddiy poll oynasi — odatda <see cref="AgentBridgeOptions.EventsLookBack"/> (2 kun). Oxirgi muvaffaqiyatli polldan
    /// (shu jarayonda — xotirada; qayta ishga tushgach — bazada <see cref="TerminalCursor.PolledAt"/>, 0.3.4 bazasida u yo'q — kursor
    /// yangilangan vaqt) beri undan ko'p o'tgan bo'lsa — agent to'xtagan yoki terminal tarmoqdan uzilgan (u tanishlarni baribir yozadi) —
    /// shu vaqtdan +1 soat, <see cref="AgentBridgeOptions.EventsMaxLookBack"/> gacha: oradagi tanishlar jim yo'qolmasin (kursordan
    /// keyingilari olinadi, allaqachon yetkazilgani serverda takror). Chegaradan oshsa — log va terminal holatida ochiq yozuv.
    /// </summary>
    private TimeSpan CatchUpLookBack(TerminalConfig terminal, TerminalRuntime rt, TerminalCursor? cursorRow, DateTimeOffset now, TimeSpan lookBack)
    {
        if ((rt.LastPollAt ?? cursorRow?.PolledAt ?? cursorRow?.UpdatedAt) is not { } last)
            return lookBack; // hali hech o'qilmagan — kursor ham yo'q (dastlabki import yo'li)
        var needed = now - last + TimeSpan.FromHours(1);
        if (needed <= lookBack)
            return lookBack;
        if (needed <= _options.EventsMaxLookBack)
        {
            _log($"Terminal ({terminal.Name}) {(now - last).TotalDays:0.#} kun o'qilmagan edi — {needed.TotalDays:0.#} kunlik tanishlar o'qiladi");
            return needed;
        }
        var from = TimeZoneInfo.ConvertTime(now - _options.EventsMaxLookBack, TimeZoneInfo.Local);
        rt.GapNotice = $"{(int)(now - last).TotalDays} kun uzilish — {from:dd.MM.yyyy} dan oldingi tanishlar o'qilmadi";
        rt.GapNoticeUntil = now + _options.GapNoticeDuration;
        _log($"Terminal ({terminal.Name}): {rt.GapNotice} (terminaldan {_options.EventsMaxLookBack.TotalDays:0} kunlik tanishlar o'qiladi)");
        return _options.EventsMaxLookBack;
    }

    /// <summary>
    /// 0.3.5 (Fable ko'rigi 2): dastlabki import oynasi — <paramref name="days"/> kun oldingi MAHALLIY yarim tundan (o'sha soatdan emas).
    /// Tarixiy tanishlarda tugma holati yo'q — server kunning birinchi tanishini Keldi deb oladi; oyna smena o'rtasidan boshlansa o'sha
    /// kunning juftlari teskari bo'lardi.
    /// </summary>
    private TimeSpan InitialLookBack(DateTimeOffset now, int days)
    {
        var zone = _options.LocalZone ?? TimeZoneInfo.Local;
        var day = TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(-days);
        return now - new DateTimeOffset(day, zone.GetUtcOffset(day));
    }

    /// <summary>Terminal holati (server, LastError): ulanish xatosi, G6-lite to'qnashuvi va W uzilish yozuvi (muddati o'tmagan) — birga, qisqa.</summary>
    private static string? LastErrorOf(TerminalRuntime rt, DateTimeOffset now)
    {
        var parts = new[] { rt.Error, rt.ConflictNotice, rt.GapNotice is not null && now < rt.GapNoticeUntil ? rt.GapNotice : null }.Where(p => p is not null).ToList();
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    // ---------- 0.3.5 G6-lite: terminaldagi mavjud foydalanuvchini jim buzmaslik ----------

    /// <summary>Terminal foydalanuvchilari tabel bo'yicha (raqam bo'lmagani o'tkaziladi; takror — birinchisi).</summary>
    private static Dictionary<int, TerminalUser> ByTabel(IReadOnlyList<TerminalUser> users)
    {
        var result = new Dictionary<int, TerminalUser>();
        foreach (var u in users)
            if (int.TryParse(u.EmployeeNo, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var t) && t > 0)
                result.TryAdd(t, u);
        return result;
    }

    /// <summary>To'qnashuv o'zgarmaganini bilish uchun: xodim ma'lumoti (imzo) va yuz versiyasi.</summary>
    private static string ConflictKey(AgentEmployee e) => $"{e.Signature}|{e.FaceUpdatedAt?.UtcTicks}";

    /// <summary>
    /// G6-lite: terminaldagi shu tabelli foydalanuvchi BOSHQA odam — yozilmaydi/o'chirilmaydi: yuzi bor (yuzsizni qayta yozish zarar
    /// qilmaydi), yozuv bizniki emas (terminaldagi ism biz oxirgi yozgan/importda ko'rgan ismga teng emas yoki belgi yo'q) va ism
    /// serverdagisiga (nofaol/o'chirilgan xodimda — agent keshidagi oxirgi ism) <see cref="Oylik.Core.Domain.NameMatch"/> bo'yicha mos emas.
    /// </summary>
    private static bool IsForeign(AgentEmployee e, TerminalEmployee? mark, TerminalUser? onTerminal) =>
        onTerminal is { HasFace: true } u && !IsOurs(u.Name, mark) && !Oylik.Core.Domain.NameMatch.Same(u.Name, e.FullName);

    /// <summary>
    /// Terminaldagi ism bizniki: yozuvdan keyin terminal qaytargan / importdagi ism (<see cref="TerminalEmployee.TerminalName"/>) bilan
    /// aynan teng YOKI imzodagi biz oxirgi yozgan ism bilan mos yoki uning boshi (terminal uzun ismni kesadi). Ikkalasi ham: terminal ismi
    /// eskirgan bo'lishi mumkin (yozuvdan keyin qayta o'qib bo'lmadi; 0.3.4 belgisida yo'q) — imzo esa har yozuvda yangilanadi.
    /// </summary>
    private static bool IsOurs(string terminalName, TerminalEmployee? mark)
    {
        if (mark?.TerminalName is { } ours && terminalName == ours)
            return true;
        if (WrittenName(mark?.WrittenSignature) is not { } written)
            return false;
        var name = terminalName.Trim();
        return Oylik.Core.Domain.NameMatch.Same(name, written) || (name.Length > 0 && written.StartsWith(name, StringComparison.Ordinal));
    }

    /// <summary>Imzo «tabel|ism|faol» dan ism (<see cref="AgentEmployee.Signature"/>); yo'q/buzuq — null.</summary>
    private static string? WrittenName(string? signature)
    {
        if (signature is null)
            return null;
        var first = signature.IndexOf('|');
        var last = signature.LastIndexOf('|');
        return first >= 0 && last > first ? signature[(first + 1)..last] : null;
    }

    /// <summary>«tabel 1, 12: terminaldagi ism boshqa — tegilmadi» (ismsiz; ko'p bo'lsa qisqartiriladi).</summary>
    private static string ForeignNotice(List<int> tabels)
    {
        const int shown = 10;
        var sorted = tabels.Distinct().Order().ToList();
        var list = string.Join(", ", sorted.Take(shown)) + (sorted.Count > shown ? $" va yana {sorted.Count - shown}" : "");
        return $"tabel {list}: terminaldagi ism boshqa — tegilmadi";
    }

    /// <summary>
    /// G6-lite: yozilgan xodimlarning terminal saqlagan ismi (kesilgan/o'zgartirilgan bo'lishi mumkin) belgiga — keyingi qayta nomlashda
    /// o'zimizniki deb taniladi. Bir marta ro'yxat; o'qib bo'lmasa — keyingi yozuvda (imzodagi ism zaxira).
    /// </summary>
    private async Task ReadBackNamesAsync(HikTerminalClient client, string key, List<AgentEmployee> written, string terminalName, CancellationToken ct)
    {
        if (written.Count == 0)
            return;
        IReadOnlyList<TerminalUser> users;
        try
        {
            users = await client.ListUsersAsync(ct);
        }
        catch (TerminalException ex)
        {
            _log($"Terminaldagi ismlarni o'qib bo'lmadi ({terminalName}): {ex.Message}");
            return;
        }
        var byTabel = ByTabel(users);
        foreach (var e in written)
            if (byTabel.TryGetValue(e.TabelNo, out var u))
                await store.MarkTerminalNameAsync(key, e.Id, u.Name, ct);
    }

    private static bool NeedsWrite(AgentEmployee e, TerminalEmployee? mark) =>
        e.IsActive ? mark?.WrittenSignature != e.Signature : mark is { WrittenSignature: not null } && mark.WrittenSignature != e.Signature;

    private static bool NeedsFace(AgentEmployee e, TerminalEmployee? mark) =>
        e.IsActive && e.FaceUpdatedAt is { } at && (mark?.FaceWrittenAt is null || mark.FaceWrittenAt < at);

    /// <summary>
    /// Terminal mijozi: agent.json dagi manzil; javob bermasa — seriya bo'yicha tarmoq skani (backoff), topilsa manzil agent.json da
    /// yangilanadi. Seriya bilingach/almashsa — <see cref="LearnSerialAsync"/>; soat farqi o'lchanadi.
    /// </summary>
    private async Task<(HikTerminalClient? Client, TerminalInfo? Info, TerminalConfig Terminal)> AcquireAsync(TerminalConfig terminal, string pass, TerminalRuntime rt, CancellationToken ct)
    {
        var client = _terminalFactory(terminal.Url, pass);
        try
        {
            var info = await client.GetInfoAsync(ct);
            rt.DiscoverDelay = _options.DiscoverMinDelay;
            rt.NextDiscover = DateTimeOffset.MinValue;
            terminal = await LearnSerialAsync(terminal, info, ct);
            await MeasureClockAsync(client, terminal, rt, ct);
            return (client, info, terminal);
        }
        catch (TerminalException)
        {
            client.Dispose();
        }

        var serial = terminal.Serial;
        if (serial.Length == 0 || _clock.GetUtcNow() < rt.NextDiscover)
            return (null, null, terminal);
        var found = await _discover(serial, pass, ct);
        if (found is null)
        {
            rt.NextDiscover = _clock.GetUtcNow() + rt.DiscoverDelay;
            rt.DiscoverDelay = TimeSpan.FromTicks(Math.Min(rt.DiscoverDelay.Ticks * 2, _options.DiscoverMaxDelay.Ticks));
            return (null, null, terminal);
        }
        rt.DiscoverDelay = _options.DiscoverMinDelay;
        rt.NextDiscover = DateTimeOffset.MinValue;
        if (found == HikTerminalClient.NormalizeUrl(terminal.Url))
            return (null, null, terminal);
        var moved = terminal with { Url = found };
        try
        {
            await SaveOwnConfigAsync(c => c.WithTerminal(moved, terminal.Key), ct);
            terminal = moved;
            _log($"Terminal yangi IP'da topildi va {AgentConfigFile.FileName} da yangilandi ({terminal.Name}): {found}");
        }
        catch (AgentConfigException ex)
        {
            _log($"Terminal yangi IP'da topildi ({found}), lekin {AgentConfigFile.FileName} ga yozilmadi: {ex.Message}");
        }
        var movedClient = _terminalFactory(found, pass);
        try
        {
            var info = await movedClient.GetInfoAsync(ct);
            await MeasureClockAsync(movedClient, terminal, rt, ct);
            return (movedClient, info, terminal);
        }
        catch (TerminalException)
        {
            movedClient.Dispose();
            return (null, null, terminal);
        }
    }

    /// <summary>
    /// §2.7: terminal soati − agent soati (soniya); ±2 daqiqadan oshsa bir marta ogohlantirish; vaqt API bo'lmasa — null.
    /// agent.json <c>autoClockFix</c> yoqiq bo'lsa — farq chegaradan oshganda agent soatini (server bilan sinxron) terminalga yozadi, kuniga bir marta.
    /// </summary>
    private async Task MeasureClockAsync(HikTerminalClient client, TerminalConfig terminal, TerminalRuntime rt, CancellationToken ct)
    {
        try
        {
            var now = _clock.GetUtcNow();
            var terminalTime = await client.GetTimeAsync(ct);
            var drift = (int)Math.Round((terminalTime - now).TotalSeconds);
            rt.ClockDriftSec = drift;
            if (Math.Abs(drift) > _options.ClockDriftWarning.TotalSeconds)
            {
                if (store.Config.AutoClockFix && (rt.ClockFixedAt is null || rt.ClockFixedAt.Value.Date != now.Date))
                {
                    rt.ClockFixedAt = now;
                    try
                    {
                        await client.SetTimeAsync(now.ToOffset(terminalTime.Offset), ct);
                        var after = (int)Math.Round((await client.GetTimeAsync(ct) - _clock.GetUtcNow()).TotalSeconds);
                        rt.ClockDriftSec = after;
                        _log($"Terminal soati tuzatildi ({terminal.Name}): farq {drift:+#;-#;0} s → {after:+#;-#;0} s");
                        rt.DriftWarned = Math.Abs(after) > _options.ClockDriftWarning.TotalSeconds;
                        return;
                    }
                    catch (Exception ex) when (IsTerminalError(ex) && !ct.IsCancellationRequested)
                    {
                        _log($"Terminal soatini tuzatib bo'lmadi ({terminal.Name}): {ex.Message}");
                    }
                }
                if (!rt.DriftWarned)
                    _log($"Terminal soati farqi ({terminal.Name}): {drift:+#;-#;0} s — terminal vaqtini tekshiring");
                rt.DriftWarned = true;
            }
            else
                rt.DriftWarned = false;
        }
        catch (Exception ex) when (IsTerminalError(ex) && !ct.IsCancellationRequested)
        {
            rt.ClockDriftSec = null;
        }
    }

    /// <summary>
    /// Seriya bilinmagan terminal (agent.json da bo'sh) birinchi ulanganda — seriya yoziladi, parol/kursor/belgilar manzil kalitidan seriya
    /// kalitiga ko'chadi. Seriya ALMASHSA (o'sha manzilda boshqa qurilma) — yangi seriya yoziladi, parol ko'chadi, kursor va belgilar yangi
    /// qurilma uchun 0 dan. agent.json yozilmasa (takror seriya) — eski sozlama bilan davom.
    /// </summary>
    private async Task<TerminalConfig> LearnSerialAsync(TerminalConfig terminal, TerminalInfo info, CancellationToken ct)
    {
        var serial = info.SerialNumber?.Trim() ?? "";
        if (serial.Length == 0 || terminal.Serial == serial)
            return terminal;
        var oldKey = terminal.Key;
        var updated = terminal with { Serial = serial };
        store.Secrets.RenameTerminal(oldKey, updated.Key); // Save ro'yxatda yo'q kalit parolini o'chiradi — avval ko'chiramiz
        try
        {
            await SaveOwnConfigAsync(c => c.WithTerminal(updated, oldKey), ct);
        }
        catch (AgentConfigException ex)
        {
            store.Secrets.RenameTerminal(updated.Key, oldKey);
            _log($"Terminal seriyasi {serial} {AgentConfigFile.FileName} ga yozilmadi: {ex.Message}");
            return terminal;
        }
        if (_runtimes.TryRemove(oldKey, out var rt))
            _runtimes[updated.Key] = rt;
        if (terminal.Serial.Length == 0)
        {
            await store.RenameCursorAsync(oldKey, updated.Key, ct);
            await store.RenameTerminalMarksAsync(oldKey, updated.Key, ct);
            _log($"Terminal seriyasi aniqlandi va saqlandi: {serial} ({terminal.Name})");
        }
        else
            _log($"Terminal almashgan ({terminal.Name}): {terminal.Serial} → {serial} — tarix va yozuvlar yangi qurilmadan");
        return updated;
    }

    /// <summary>
    /// Xodimni terminalga yozadi (kerak bo'lsa) va yuzini qaytaradi: birinchi yozuv (belgi yo'q) yoki yuz versiyasi eskirgan bo'lsa —
    /// serverdan yuz olinadi va yuklanadi (server bo'lmasa — faqat xodim). Nofaol xodim terminaldan o'chiriladi. true — xodim yozildi/o'chirildi.
    /// </summary>
    /// <param name="terminalFaced">Terminalda yuzi bor tabellar — shu terminalga birinchi yozuvda (belgi yo'q) ularning yuzi ustiga yozilmaydi,
    /// faqat serverdagi versiya bilan belgilanadi (F6); null — tekshirilmaydi (PushAll — admin ongli ravishda hammasini qayta yozadi).</param>
    private async Task<bool> WriteEmployeeAsync(HikTerminalClient client, IAgentServer? server, string key, AgentEmployee e, TerminalEmployee? mark,
        CancellationToken ct, IReadOnlySet<int>? terminalFaced = null)
    {
        var wrote = false;
        var firstWrite = mark?.WrittenSignature is null;
        if (!e.IsActive)
        {
            if (NeedsWrite(e, mark))
            {
                await client.DeleteUserAsync(e.EmployeeNo, ct); // nofaol — hamma terminaldan o'chadi (yuzi bilan)
                await store.MarkTerminalWrittenAsync(key, e.Id, e.Signature, ct);
                await store.MarkTerminalFaceAsync(key, e.Id, null, ct);
                await store.MarkTerminalNameAsync(key, e.Id, null, ct);
                wrote = true;
            }
            return wrote;
        }
        if (NeedsWrite(e, mark))
        {
            await client.UpsertUserAsync(e.EmployeeNo, e.FullName, e.IsActive, ct);
            await store.MarkTerminalWrittenAsync(key, e.Id, e.Signature, ct);
            wrote = true;
        }
        if (server is not null && (firstWrite || NeedsFace(e, mark)))
        {
            var face = await server.GetFaceAsync(e.Id, ct);
            if (face is not null && (mark?.FaceWrittenAt is null || mark.FaceWrittenAt < face.UpdatedAt))
            {
                // F6: birinchi yozuvda terminalda yuz allaqachon bor (eski agent / boshqa o'rnatma / qo'lda yozilgan) — qayta yuklanmaydi
                // (UploadFace avval o'chiradi: terminal rasmni rad etsa odam yuzsiz qolardi), faqat belgilanadi; keyingi yuz versiyasi yoziladi.
                var keepTerminalFace = firstWrite && terminalFaced?.Contains(e.TabelNo) == true;
                if (!keepTerminalFace)
                    await client.UploadFaceAsync(e.EmployeeNo, Convert.FromBase64String(face.JpegBase64), ct);
                await store.MarkTerminalFaceAsync(key, e.Id, face.UpdatedAt, ct);
                if (e.FaceUpdatedAt is null || e.FaceUpdatedAt < face.UpdatedAt)
                    await store.MarkFaceWrittenAsync(e.Id, face.UpdatedAt, ct); // keshda serverdagi versiya (keyingi terminallar uchun)
            }
        }
        return wrote;
    }

    /// <summary>Terminaldagi yuzi bor foydalanuvchilarning tabellari (raqam bo'lmaganlar o'tkaziladi).</summary>
    private static IEnumerable<int> FacedTabels(IReadOnlyList<TerminalUser> users) =>
        users.Where(u => u.HasFace)
            .Select(u => int.TryParse(u.EmployeeNo, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : 0)
            .Where(t => t > 0).Distinct();

    /// <summary>
    /// Tiklash: terminalda yuzi bor, shu terminal uchun hali yuz belgisi yo'q xodim — serverda yuz yo'q bo'lsa terminaldan yuklab serverga
    /// qo'yiladi (birinchi topilgan terminaldan); bor bo'lsa faqat belgilanadi. Har xodim bir marta; terminal xatosi — keyingi oraliqda qayta.
    /// </summary>
    /// <param name="foreign">G6-lite: terminalda shu tabelda BOSHQA odam (<see cref="IsForeign"/>) — uning yuzi xodimimizga
    /// ko'chirilmaydi va «terminalda bor» deb belgilanmaydi (aks holda boshqa odam yuzi serverga, u yerdan boshqa terminallarga ketadi).</param>
    private async Task<int> ImportFacesAsync(IAgentServer server, HikTerminalClient client, string key, IReadOnlyList<TerminalUser> users,
        List<AgentEmployee> employees, string terminalName, List<int> foreign, CancellationToken ct)
    {
        var faced = FacedTabels(users).ToHashSet();
        var onTerminal = ByTabel(users);
        var (byTabel, _) = AgentAttendance.IndexByTabel(employees);
        var marks = await store.GetTerminalMarksAsync(key, ct);
        var copied = 0;
        foreach (var e in byTabel.Values.Where(e => faced.Contains(e.TabelNo) && marks.GetValueOrDefault(e.Id)?.FaceWrittenAt is null))
        {
            if (IsForeign(e, marks.GetValueOrDefault(e.Id), onTerminal.GetValueOrDefault(e.TabelNo)))
            {
                foreign.Add(e.TabelNo);
                continue;
            }
            var existing = await server.GetFaceAsync(e.Id, ct);
            if (existing is not null)
            {
                await store.MarkTerminalFaceAsync(key, e.Id, existing.UpdatedAt, ct);
                await store.MarkFaceWrittenAsync(e.Id, existing.UpdatedAt, ct);
                continue;
            }
            byte[]? jpeg;
            try
            {
                jpeg = await client.DownloadFaceAsync(e.EmployeeNo, ct);
            }
            catch (TerminalException ex)
            {
                _log($"Terminaldan yuzni olib bo'lmadi ({terminalName}, tabel {e.TabelNo}): {ex.Message}");
                continue;
            }
            if (jpeg is null)
                continue; // ro'yxatda «yuz bor», lekin yuklanmadi — keyingi oraliqda qayta
            var put = await server.PutFaceAsync(e.Id, jpeg, ct);
            await store.MarkTerminalFaceAsync(key, e.Id, put.UpdatedAt, ct);
            await store.MarkFaceWrittenAsync(e.Id, put.UpdatedAt, ct);
            copied++;
        }
        if (copied > 0)
            _log($"Terminaldan serverga {copied} yuz ko'chirildi ({terminalName})");
        return copied;
    }

    /// <summary>Terminaldagi serverda yo'q tabellar → serverga yangi xodim (Agent kalit faqat yangi yaratadi) → keshga.</summary>
    private async Task<AgentImportSummary?> ImportAsync(IAgentServer server, string key, IReadOnlyList<TerminalUser> users, List<AgentEmployee> employees,
        DateTimeOffset now, string terminalName, CancellationToken ct)
    {
        var known = (await store.GetEmployeesAsync(ct)).Where(e => e.TabelNo > 0).Select(e => e.TabelNo).ToHashSet(); // parallel terminal qo'shgan bo'lishi mumkin
        var seen = new HashSet<int>();
        var toCreate = new List<EmployeeDto>();
        var terminalNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var existing = 0;
        var skipped = 0;
        foreach (var u in users)
        {
            if (!int.TryParse(u.EmployeeNo, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var tabel)
                || tabel <= 0 || !seen.Add(tabel))
            {
                skipped++;
                continue;
            }
            if (known.Contains(tabel))
            {
                existing++;
                continue;
            }
            if (string.IsNullOrWhiteSpace(u.Name))
            {
                skipped++;
                continue;
            }
            toCreate.Add(new EmployeeDto(Guid.NewGuid(), u.Name.Trim(), null, true, now, null, tabel.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            terminalNames[tabel.ToString(System.Globalization.CultureInfo.InvariantCulture)] = u.Name;
        }
        if (toCreate.Count > 0)
        {
            var put = await server.PutEmployeesAsync(toCreate, ct);
            if (put.Skipped > 0)
                _log($"Server {put.Skipped} ta tabelni qabul qilmadi (band yoki mavjud) — keyingi pull'da aniqlanadi");
            await store.UpsertEmployeesAsync(toCreate, ct);
            // Shu terminalda allaqachon bor — qayta yozilmaydi (boshqa terminallarga oddiy yo'l bilan yoziladi). G6-lite: terminaldagi ism
            // belgiga — keyingi qayta nomlash (desktopda) o'zimizniki deb o'tadi.
            foreach (var d in toCreate)
            {
                await store.MarkTerminalWrittenAsync(key, d.Id, new AgentEmployee { TabelNo = ServerClient.ParseTabelNo(d.TabelNo) ?? 0, FullName = d.FullName, IsActive = true }.Signature, ct);
                await store.MarkTerminalNameAsync(key, d.Id, terminalNames[d.TabelNo!], ct);
            }
            _log($"Terminaldan xodim importi ({terminalName}): yangi {toCreate.Count}, bor {existing}, o'tkazildi {skipped}");
            _employeesDue = true; // server Id/UpdatedAt bilan qaytaradi
        }
        return toCreate.Count > 0 || existing > 0 || skipped > 0 ? new AgentImportSummary(toCreate.Count, existing, skipped) : null;
    }

    /// <summary>Bitta buyruq shu terminalda. Qaytaradi (natija, xato) — xato bo'lsa natija null.</summary>
    private async Task<(string? Result, string? Error)> RunCommandAsync(IAgentServer? server, HikTerminalClient client, string key, TerminalCommandDto cmd,
        List<AgentEmployee> employees, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.CommandTimeout);
        try
        {
            return (await ExecuteAsync(server, client, key, cmd, employees, cts.Token), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TerminalException or HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or FormatException or ServerException)
        {
            return (null, ex is OperationCanceledException ? "Vaqt tugadi" : ex.Message);
        }
    }

    /// <summary>
    /// Yuz buyrug'i foydalanuvchini (ism bilan) qayta yozdi: imzo — yangi, terminal qaytargan ism esa noma'lum (eskisi — import/oldingi
    /// yozuvdagi shakl) → tozalanadi; G6-lite tekshiruvi imzodagi ism bilan (<see cref="IsOurs"/>).
    /// </summary>
    private async Task MarkRewrittenAsync(string key, AgentEmployee e, CancellationToken ct)
    {
        await store.MarkTerminalWrittenAsync(key, e.Id, e.Signature, ct);
        await store.MarkTerminalNameAsync(key, e.Id, null, ct);
    }

    private async Task<string?> ExecuteAsync(IAgentServer? server, HikTerminalClient client, string key, TerminalCommandDto cmd, List<AgentEmployee> employees, CancellationToken ct)
    {
        AgentEmployee Employee()
        {
            var e = employees.FirstOrDefault(x => x.Id == cmd.EmployeeId)
                ?? throw new InvalidOperationException("Xodim agent keshida yo'q (server bilan sinxron kutilmoqda)");
            if (e.TabelNo <= 0)
                throw new InvalidOperationException("Xodimning tabel raqami yo'q");
            return e;
        }

        switch (cmd.Type)
        {
            case TerminalCommandType.CaptureFace:
            {
                var e = Employee();
                await client.UpsertUserAsync(e.EmployeeNo, e.FullName, e.IsActive, ct);
                var jpeg = await client.CaptureFaceAsync(ct);
                await client.UploadFaceAsync(e.EmployeeNo, jpeg, ct);
                await MarkRewrittenAsync(key, e, ct);
                await store.MarkTerminalFaceAsync(key, e.Id, _clock.GetUtcNow(), ct);
                return Convert.ToBase64String(jpeg);
            }
            case TerminalCommandType.UploadFace:
            {
                var e = Employee();
                if (string.IsNullOrEmpty(cmd.PayloadBase64))
                    throw new InvalidOperationException("Rasm berilmagan");
                var jpeg = Convert.FromBase64String(cmd.PayloadBase64);
                await client.UpsertUserAsync(e.EmployeeNo, e.FullName, e.IsActive, ct);
                await client.UploadFaceAsync(e.EmployeeNo, jpeg, ct);
                await MarkRewrittenAsync(key, e, ct);
                await store.MarkTerminalFaceAsync(key, e.Id, _clock.GetUtcNow(), ct);
                return null;
            }
            case TerminalCommandType.DeleteUser:
            {
                var e = Employee();
                await client.DeleteUserAsync(e.EmployeeNo, ct);
                await store.MarkTerminalWrittenAsync(key, e.Id, e.Signature, ct); // o'zgarmaguncha qayta yozilmaydi
                await store.MarkTerminalFaceAsync(key, e.Id, null, ct);
                await store.MarkTerminalNameAsync(key, e.Id, null, ct);
                return null;
            }
            case TerminalCommandType.PushAll:
            {
                // Admin ongli buyrug'i — G6-lite to'qnashuvi e'tiborsiz (bu tasdiq): hammasi yoziladi, belgilar (terminal ismi bilan) yangilanadi.
                await store.ResetTerminalMarksAsync(key, ct);
                var faces = 0;
                var active = employees.Where(x => x.TabelNo > 0 && x.IsActive).ToList();
                foreach (var e in active)
                {
                    await WriteEmployeeAsync(client, server, key, e, null, ct);
                    if ((await store.GetTerminalMarksAsync(key, ct)).GetValueOrDefault(e.Id)?.FaceWrittenAt is not null)
                        faces++;
                }
                await ReadBackNamesAsync(client, key, active, key, ct);
                RuntimeOf(key).Conflicts.Clear();
                RuntimeOf(key).FaceImportConflicts = [];
                return $"{employees.Count(x => x.TabelNo > 0 && x.IsActive)}/{faces}";
            }
            case TerminalCommandType.SetMode:
            {
                var requireConfirm = ParseBoolPayload(cmd.PayloadBase64); // base64 ichida UTF-8 "true"/"false" (yoki ochiq matn)
                await client.SetAttendanceModeAsync(requireConfirm, ct);
                await client.SetAttendanceKeysAsync(requireConfirm, ct);
                await SaveOwnConfigAsync(c => c.FindByKey(key) is { } t
                    ? c.WithTerminal(t with { Mode = requireConfirm ? TerminalMode.Button : t.Mode == TerminalMode.Button ? TerminalMode.Auto : t.Mode })
                    : c, ct);
                RuntimeOf(key).RequireConfirm = requireConfirm;
                _nextStatusAt = DateTimeOffset.MinValue; // rejim o'zgardi — holat darhol serverga
                return null;
            }
            case TerminalCommandType.WipeUsers:
            {
                var users = await client.ListUsersAsync(ct);
                foreach (var u in users)
                    await client.DeleteUserAsync(u.EmployeeNo, ct);
                await store.ResetTerminalMarksAsync(key, ct); // keyingi tick faol xodimlarni qayta yozadi (yuzlari serverdan)
                return users.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            default:
                throw new InvalidOperationException($"Noma'lum buyruq: {cmd.Type}");
        }
    }

    /// <summary>SetMode payload: base64(UTF-8 "true"/"false"); ochiq "true"/"false" ham qabul qilinadi.</summary>
    internal static bool ParseBoolPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return false;
        var text = payload.Trim();
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (text.Equals("false", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(text)).Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task PublishStatusAsync(AgentState s, List<TerminalConfig> enabled, string? terminalError, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var zone = TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var dayStart = new DateTimeOffset(localNow.Date, localNow.Offset);
        var lines = enabled.Select(t =>
        {
            var rt = RuntimeOf(t.Key);
            return new TerminalLine(t.Key, t.Name, rt.Connected, rt.Error, rt.ClockDriftSec, rt.LastPollAt);
        }).ToList();
        var status = new AgentStatus
        {
            Language = s.Language,
            TerminalEnabled = enabled.Count > 0,
            TerminalConnected = lines.Count > 0 && lines.All(l => l.Online),
            LastPollAt = lines.Select(l => l.LastPollAt).Where(p => p is not null).Max(),
            TerminalError = terminalError,
            TodayEvents = await store.CountAcceptedTapsSinceAsync(dayStart, ct),
            ServerConfigured = store.ServerConfigured,
            LastSyncAt = s.LastSyncAt,
            SyncError = _syncError,
            Realtime = _realtime.State,
            WaitingTerminals = 0,
            Terminals = lines,
            ConfigError = store.ConfigError,
            UpdatedAt = now,
        };
        Volatile.Write(ref _status, status);
        StatusChanged?.Invoke(status);
    }

    /// <summary>Keyingi tick'gacha pauza: buyruq kutilayotgan yoki hub uzilgan bo'lsa — qisqa (5 s), aks holda PollInterval; Wake uzadi.</summary>
    private TimeSpan Delay()
    {
        if (store.ServerConfigured && (_pendingCommands || _realtime.State != RealtimeState.Connected))
            return _options.PollInterval < Api.CommandPollInterval ? _options.PollInterval : Api.CommandPollInterval;
        return _options.PollInterval;
    }

    /// <summary>To'xtatilguncha sikl: tick → pauza (Wake bilan uziladi). Kutilmagan xato log qilinadi.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await TickAsync(ct);
                if (r.TerminalError is not null)
                    _log($"Terminal: {r.TerminalError}");
                if (r.ServerError is not null)
                    _log($"Server: {r.ServerError}");
                TickCompleted?.Invoke(r);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"Agent tick xatosi: {ex}");
            }
            Task wake;
            lock (_wakeLock)
                wake = _wake.Task;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delay = Task.Delay(Delay(), _clock, cts.Token);
                await Task.WhenAny(delay, wake);
                cts.Cancel();
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
        _realtime.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
    }
}
