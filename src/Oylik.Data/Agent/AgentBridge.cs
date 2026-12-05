using System.Net;
using Oylik.Contracts;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;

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

    /// <summary>Jo'natilgan voqealar shundan eski bo'lsa tozalanadi (almashinuv uchun oxirgi kunlar yetadi).</summary>
    public TimeSpan EventsRetention { get; init; } = TimeSpan.FromDays(3);

    /// <summary>Bitta buyruq uchun chegara (yuz olish ~40 s).</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>Terminal topilmasa tarmoq skanlari orasidagi eng qisqa / eng uzun pauza (2 baravardan oshadi).</summary>
    public TimeSpan DiscoverMinDelay { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan DiscoverMaxDelay { get; init; } = TimeSpan.FromMinutes(2);

    public string AgentName { get; init; } = Environment.MachineName;
    public string AgentVersion { get; init; } = typeof(AgentBridge).Assembly.GetName().Version?.ToString(3) ?? "0";
}

/// <summary>Terminal → server xodim importi natijasi: yangi yaratilgan / serverda bor edi / o'tkazib yuborilgan.</summary>
public sealed record AgentImportSummary(int Added, int Existing, int Skipped);

/// <summary>Bitta tick natijasi (log va testlar uchun).</summary>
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
    int FacesImported = 0);

/// <summary>
/// Bosqich 5 (zanjir): agentning asosiy sikli — Server ↔ Agent ↔ Terminal. Desktop bazasi yo'q, faqat <see cref="AgentStore"/>.
/// Har tick: xodimlar pull (turtki/interval) → terminal: buyruqlar → xodimlarni yozish → voqealar (Keldi/Ketdi agentda) →
/// outbox push → holat hisoboti. Xatolar tick'ni yiqitmaydi — keyingi tick'da qayta.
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
    private bool _terminalWasConnected;
    private DateTimeOffset? _lastPollAt;
    /// <summary>Dastlabki import (kursor 0) shu jarayonda bajarildi — terminalda voqea bo'lmasa ham qayta urinmaslik uchun.</summary>
    private bool _initialImported;
    private bool _initialPostponedLogged;
    /// <summary>Bosqich 8 §0.2: «xodim yo'q — Davom et kutilmoqda» logi bir marta (holat o'zgarsa qaytadan).</summary>
    private bool _awaitingConfirmLogged;
    private string? _lastReportedError;
    private bool? _lastReportedOnline;
    private string? _syncError;
    private int _userCount;
    private List<int> _facedTabels = [];
    /// <summary>Terminalning joriy davomat rejimi (ekranda Kelish/Ketish tanlansinmi); null — terminal oflayn/noma'lum.</summary>
    private bool? _requireConfirm;
    private TimeSpan _discoverDelay = TimeSpan.FromSeconds(20);
    private DateTimeOffset _nextDiscover = DateTimeOffset.MinValue;
    private AgentStatus _status = AgentStatus.Initial;

    public AgentStore Store => store;
    public AgentBridgeOptions Options => _options;
    public RealtimeChannel Realtime => _realtime;

    /// <summary>6.1: joriy server ulanishi (testlar/holat uchun); soxta server yoki sozlanmagan — null.</summary>
    public ServerConnection? Connection => _connection;

    /// <summary>Oxirgi tick holati (o'zgarmas; istalgan oqimdan).</summary>
    public AgentStatus Status => Volatile.Read(ref _status);

    /// <summary>Har tick'dan keyin (agent oqimida) — tray shu orqali yangilanadi.</summary>
    public event Action<AgentStatus>? StatusChanged;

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
            _employeesDue = true;
            _commandsDue = true;
            _nextStatusAt = DateTimeOffset.MinValue;
            Wake();
        };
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
            // Hub ulandi (birinchi marta ham, uzilishdan keyin ham) — catch-up: uzilish paytidagi turtkilar yo'qolgan; serverda
            // ulanish guruhga (installation) handshake'dan KEYIN qo'shiladi — shu oynada yuborilgan turtki ham yetib kelmaydi.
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

    private static string ServerKey(AgentState s) => $"{s.LocalServerUrl}|{s.ServerUrl}|{s.ApiKey}";

    private IAgentServer? EnsureServer(AgentState s)
    {
        if (!s.ServerConfigured)
        {
            _server = null;
            _serverKey = null;
            _connection?.Dispose(); // server bekor (boshqa serverga o'tish / kalit o'chdi) — fon taymeri qolmasin
            _connection = null;
            return null;
        }
        var key = ServerKey(s);
        if (_server is not null && _serverKey == key)
            return _server;
        var apiKey = SecretProtector.Unprotect(s.ApiKey);
        if (apiKey is null)
        {
            _server = null;
            _serverKey = null;
            return null; // kalit boshqa Windows foydalanuvchisi uchun — holatda ko'rinadi
        }
        _server = serverFactory?.Invoke(s) ?? new HttpAgentServer(CreateConnection(s, apiKey));
        _serverKey = key;
        _employeesDue = true;
        _commandsDue = true;
        return _server;
    }

    /// <summary>
    /// 6.1: lokal (asosiy) → global (zaxira) ulanish: eslab qolingan server ID bilan (boshqa ID'li manzilga kalit ketmaydi), birinchi
    /// ID agent.db ga yoziladi, LAN qidiruvi lokal manzilni yangilasa — saqlanadi; yo'l almashsa hub keyingi tick'da tirik manzil bilan
    /// qayta quriladi (<see cref="RealtimeChannel.EnsureAsync"/> manzil bo'yicha). Eski ulanish Dispose (fon taymeri qolmasin).
    /// </summary>
    private ServerConnection CreateConnection(AgentState s, string apiKey)
    {
        _connection?.Dispose();
        var connection = new ServerConnection(s.LocalServerUrl, s.ServerUrl, apiKey, _clock, serverHttp, new ServerConnectionOptions
        {
            KnownServerId = s.ServerId,
            OnServerIdLearned = async id =>
            {
                await store.UpdateCursorAsync(st => st.ServerId = id);
                _log($"Server ID eslab qolindi: {id}");
            },
            OnLocalUrlFound = async url =>
            {
                await store.UpdateCursorAsync(st => st.LocalServerUrl = url);
                _serverKey = ServerKey(store.State); // o'sha ulanish davom etadi — qayta qurilmaydi
                _log($"Server lokal manzili topildi: {url}");
            },
            Discovery = serverDiscovery,
            Log = _log,
        });
        connection.RouteChanged += _ => Wake(); // tirik manzil almashdi — hub keyingi tick'da qayta quriladi
        _connection = connection;
        return connection;
    }

    /// <summary>Bitta tick. Tarmoq/terminal xatolari natijada qaytadi (otilmaydi).</summary>
    public async Task<AgentBridgeTick> TickAsync(CancellationToken ct = default)
    {
        if (!_hooked)
            await InitializeAsync(ct);
        var s = store.State;
        var now = _clock.GetUtcNow();
        string? serverError = null;
        string? terminalError = null;
        var pulled = 0;
        var written = 0;
        var added = 0;
        var facesImported = 0;
        var sent = 0;
        var commandsRun = 0;
        var statusReported = false;
        AgentImportSummary? import = null;

        var server = EnsureServer(s);
        var apiKeyUnreadable = s.ApiKey is { Length: > 0 } && SecretProtector.Unprotect(s.ApiKey) is null;
        if (apiKeyUnreadable)
            serverError = "Server kaliti shu foydalanuvchi hisobi uchun emas";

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
                serverError = ex.Message;
            }
        }

        // 2. Buyruqlar navbati (terminal ulanmagan bo'lsa ham o'qiladi — desktop 60 s kutmasin).
        var commands = new List<TerminalCommandDto>();
        if (server is not null && serverError is null && (_commandsDue || now >= _nextCommandsAt))
        {
            try
            {
                foreach (var c in await server.GetPendingCommandsAsync(ct))
                {
                    // Ko'p-zavod: boshqa agentga mo'ljallangan buyruq bajarilmaydi (server filtrlaydi, bu — qo'shimcha himoya).
                    if (c.TargetAgentId is { } target && s.AgentId is { } me && target != me)
                        continue;
                    if (!await store.IsCommandDoneAsync(c.Id, ct))
                        commands.Add(c);
                }
                _commandsDue = false;
                _pendingCommands = commands.Count > 0;
            }
            catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
            {
                serverError = ex.Message;
            }
            _nextCommandsAt = now + (_pendingCommands || _realtime.State != RealtimeState.Connected ? Api.CommandPollInterval : _options.CommandsSafetyInterval);
        }

        // 3. Terminal.
        var terminalConnected = false;
        TerminalInfo? info = null;
        s = store.State;
        if (s.TerminalEnabled && s.TerminalConfigured)
        {
            HikTerminalClient? client = null;
            try
            {
                (client, info) = await AcquireAsync(s, ct);
                if (client is null)
                    terminalError = "Terminal topilmadi";
                else
                {
                    terminalConnected = true;
                    var serial = info!.SerialNumber;
                    var employees = await store.GetEmployeesAsync(ct);
                    // Tiklash: kursor 0 (yangi agent / agent.db yo'qolgan) va shu jarayonda hali dastlabki import bo'lmagan.
                    var initial = s.TerminalLastSerial == 0 && !_initialImported;
                    // Bosqich 8 §0.2: serverdan xodimlar tortilgan va 0 ta — Kompyuter ID xato bo'lishi mumkin (05.12 hodisasi):
                    //     terminaldan xodim/voqea importi (3d import, yuzlar, 3c voqealar) «Davom et» tasdig'igacha to'xtaydi —
                    //     aks holda begona o'rnatmaga xodimlar yaratilib, voqealar kursor bilan tashlab yuboriladi. Xodimi bor
                    //     o'rnatma (odatiy yo'l) — avvalgidek, tasdiqsiz.
                    var awaitingConfirm = employees.Count == 0 && s.LastSyncAt is not null && !s.ImportConfirmed;
                    if (awaitingConfirm && !_awaitingConfirmLogged)
                        _log("Bu o'rnatmada xodim yo'q — Kompyuter ID to'g'rimi? Terminaldan import Sozlamalarda «Davom et» bosilguncha kutadi");
                    _awaitingConfirmLogged = awaitingConfirm;
                    // Tiklashda terminalda allaqachon yuzi bor xodimlar — birinchi yozuvda serverdagi yuz ustiga yozilmaydi.
                    var terminalFaced = initial ? FacedTabels(await client.ListUsersAsync(ct)).ToHashSet() : null;

                    // 3a. Buyruqlar — o'sha ulanishda.
                    foreach (var cmd in commands.ToList())
                    {
                        if (server is null)
                            break;
                        var ok = await RunCommandAsync(server, client, cmd, employees, ct);
                        commands.Remove(cmd);
                        commandsRun++;
                        if (ok && cmd.Type is TerminalCommandType.PushAll or TerminalCommandType.WipeUsers or TerminalCommandType.DeleteUser)
                            employees = await store.GetEmployeesAsync(ct);
                    }

                    // 3b. Yangi/o'zgargan xodimlar → terminal (ID = tabel, ism; nofaol — bloklanadi, yuzi qoladi). Terminal
                    //     serverning ko'zgusi: shu terminalga birinchi marta yozilayotgan (yoki tozalangan) faol xodimga
                    //     serverdagi yuzi ham qaytariladi (WipeUsers/yangi terminal/yangi xodim — PushAll kabi).
                    foreach (var e in employees.Where(e => e.NeedsTerminalWrite || e.NeedsFaceWrite))
                    {
                        try
                        {
                            if (await WriteEmployeeAsync(client, server, e, ct, terminalFaced))
                                written++;
                        }
                        catch (TerminalException ex)
                        {
                            _log($"Terminalga yozib bo'lmadi (tabel {e.TabelNo}): {ex.Message}");
                        }
                        catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
                        {
                            serverError = ex.Message; // yuzni serverdan olib bo'lmadi — keyingi tick
                        }
                    }
                    if (written > 0)
                        _log($"Terminalga {written} xodim yozildi");

                    // 3d. Foydalanuvchilar ro'yxati (holat uchun yuz soni) + import — holat oralig'ida bir. Voqealardan (3c) OLDIN:
                    //     terminaldagi serverda yo'q tabellar avval xodim bo'lsin — aks holda ularning voqealari noma'lum deb kursor
                    //     bilan tashlab yuboriladi. Dastlabki importda (kursor 0 — yangi agent/baza yo'qolgan) majburiy.
                    //     Keyin yuz importi: terminalda bor, serverda yo'q yuz → server (tiklash; har xodim bir marta).
                    if (initial || now >= _nextStatusAt)
                    {
                        _requireConfirm = await client.IsManualModeAsync(ct);
                        var users = await client.ListUsersAsync(ct);
                        _userCount = users.Count;
                        _facedTabels = FacedTabels(users).Order().ToList();
                        if (server is not null && serverError is null && !awaitingConfirm)
                        {
                            try
                            {
                                import = await ImportAsync(server, users, employees, now, ct);
                                if (import is { Added: > 0 })
                                    employees = await store.GetEmployeesAsync(ct); // yangi xodimlar voqealarga (va yuz importiga) ulansin
                                facesImported = await ImportFacesAsync(server, client, users, employees, ct);
                            }
                            catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
                            {
                                serverError = ex.Message;
                            }
                        }
                    }

                    // 3c. Davomat voqealari: terminal → agent qarori (Keldi/Ketdi) → outbox. Dastlabki import (kursor 0) —
                    //     InitialLookBackDays orqadan, faqat server bilan (xodim importi o'tgan bo'lsin); server yo'q — keyingi tick.
                    if (awaitingConfirm)
                    {
                        // Voqealar ham kutadi: 0 xodim bilan hammasi «noma'lum tabel» bo'lib kursor bilan yo'qolardi.
                    }
                    else if (initial && (server is null || serverError is not null))
                    {
                        if (!_initialPostponedLogged)
                            _log("Terminaldan dastlabki import keyinga qoldirildi — server yo'q");
                        _initialPostponedLogged = true;
                    }
                    else if (initial && s.InitialLookBackDays <= 0)
                    {
                        // §0.3: N=0 — tarix olinmaydi: kursor terminalning joriy oxirgi SerialNo'siga (oddiy oyna ichida ko'ringan)
                        //       qo'yiladi; oynada voqea yo'q bo'lsa kursor 0 qoladi — oddiy pollar ham shu oynadan tashqariga chiqmaydi.
                        var recent = await client.FetchFaceEventsAsync(now - _options.EventsLookBack, now.AddMinutes(1), 0, ct);
                        var cursor = recent.Count > 0 ? recent.Max(e => e.SerialNo) : 0;
                        if (cursor > s.TerminalLastSerial)
                            await store.AddEventsAsync([], cursor, ct);
                        _initialImported = true;
                        _log($"Dastlabki import o'tkazib yuborildi: kursor {cursor}");
                        _lastPollAt = now;
                    }
                    else
                    {
                        var lookBack = initial ? TimeSpan.FromDays(s.InitialLookBackDays) : _options.EventsLookBack;
                        var fetched = await client.FetchFaceEventsAsync(now - lookBack, now.AddMinutes(1), s.TerminalLastSerial, ct);
                        var (byTabel, duplicateTabels) = AgentAttendance.IndexByTabel(employees);
                        foreach (var d in duplicateTabels)
                            _log($"Takroriy tabel {d} o'tkazib yuborildi");
                        var last = await store.GetLastEventsAsync(now - _options.EventsLookBack, ct);
                        var decision = AgentAttendance.Decide(serial, fetched, s.TerminalLastSerial, byTabel, last, now);
                        if (decision.Events.Count > 0 || decision.LastSerial > s.TerminalLastSerial)
                            await store.AddEventsAsync(decision.Events, decision.LastSerial, ct);
                        added = decision.Events.Count;
                        if (initial)
                        {
                            _initialImported = true;
                            _log($"Terminaldan dastlabki import: {added} voqea ({lookBack.TotalDays:0} kun)");
                        }
                        else if (added > 0)
                            _log($"Terminaldan {added} yangi davomat voqeasi");
                        if (decision.UnknownTabel > 0)
                            _log($"Terminalda bor, serverda yo'q tabel voqealari: {decision.UnknownTabel} (import kutilmoqda)");
                        _lastPollAt = now;
                    }
                }
            }
            catch (Exception ex) when (ex is TerminalException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                terminalError = ex.Message;
            }
            finally
            {
                client?.Dispose();
            }
        }
        else if (s.TerminalEnabled)
            terminalError = "Terminal manzili/paroli kiritilmagan";

        // 3e. Terminal bo'lmagani uchun bajarilmagan buyruqlar — darhol xato bilan qaytariladi.
        if (server is not null && commands.Count > 0)
        {
            var reason = s.TerminalEnabled ? $"Terminal ulanmagan: {terminalError}" : "Terminal o'chiq (agent sozlamasi)";
            foreach (var cmd in commands)
            {
                try
                {
                    await server.PostCommandResultAsync(cmd.Id, new TerminalCommandResultRequest(reason), ct);
                    await store.LogCommandAsync(new AgentCommandLog { Id = cmd.Id, Type = cmd.Type, EmployeeId = cmd.EmployeeId, ReceivedAt = now, FinishedAt = now, Done = false, Error = reason }, ct);
                    commandsRun++;
                }
                catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
                {
                    serverError = ex.Message;
                    break;
                }
            }
            _pendingCommands = false;
        }
        _terminalWasConnected = terminalConnected;

        // 4. Outbox → server.
        if (server is not null && serverError is null)
        {
            try
            {
                var serialForDevice = info?.SerialNumber ?? s.TerminalSerial ?? "";
                while (true)
                {
                    var batch = await store.GetUnsentEventsAsync(Api.MaxEventsPageSize, ct);
                    if (batch.Count == 0)
                        break;
                    await server.PostEventsAsync(batch.Select(e => AgentAttendance.ToDto(e, serialForDevice)).ToList(), ct);
                    await store.MarkEventsSentAsync(batch.Select(e => e.Id), now, ct);
                    sent += batch.Count;
                    if (batch.Count < Api.MaxEventsPageSize)
                        break;
                }
                if (sent > 0)
                {
                    _log($"Serverga {sent} davomat voqeasi jo'natildi");
                    await store.UpdateCursorAsync(st => st.LastSyncAt = now, ct);
                }
                await store.PruneEventsAsync(now - _options.EventsRetention, ct);
            }
            catch (Exception ex) when (IsNetworkError(ex) && !ct.IsCancellationRequested)
            {
                serverError = ex.Message;
            }
        }

        // 5. Terminal holati hisoboti (har StatusInterval yoki o'zgarishda).
        if (server is not null && serverError is null)
        {
            var changed = _lastReportedOnline != terminalConnected || _lastReportedError != terminalError;
            if (changed || now >= _nextStatusAt)
            {
                try
                {
                    s = store.State;
                    var reported = await server.PutTerminalStatusAsync(new TerminalStatusDto(
                        terminalConnected, info?.SerialNumber ?? s.TerminalSerial, s.TerminalUrl, info?.Model, terminalError,
                        _lastPollAt, _userCount, _facedTabels, _options.AgentName, _options.AgentVersion,
                        RequireConfirm: terminalConnected ? _requireConfirm : null), ct);
                    statusReported = true;
                    _lastReportedOnline = terminalConnected;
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
                    serverError = ex.Message;
                }
            }
        }
        else if (now >= _nextStatusAt)
            _nextStatusAt = now + _options.StatusInterval; // server yo'q — ro'yxat baribir holat oralig'ida yangilanadi

        // 6. Real-time kanal: server javob berdi — hub ochiq; sozlanmagan — yopiq.
        _syncError = serverError;
        s = store.State;
        if (server is null)
            await _realtime.EnsureAsync(null, null, enabled: false, ct);
        else if (serverError is null)
            await _realtime.EnsureAsync(server.HubBaseUrl, SecretProtector.Unprotect(s.ApiKey), s.RealtimeEnabled, ct);

        await PublishStatusAsync(s, terminalConnected, terminalError, ct);
        return new AgentBridgeTick(terminalConnected, pulled, written, added, sent, commandsRun, statusReported, import, terminalError, serverError, facesImported);
    }

    /// <summary>Terminal mijozi: sozlamadagi manzil; javob bermasa — seriya bo'yicha tarmoq skani (backoff), topilsa manzil yangilanadi.</summary>
    private async Task<(HikTerminalClient? Client, TerminalInfo? Info)> AcquireAsync(AgentState s, CancellationToken ct)
    {
        var pass = SecretProtector.Unprotect(s.TerminalPassword);
        if (string.IsNullOrEmpty(pass))
            throw new TerminalException("Terminal paroli shu foydalanuvchi hisobi uchun emas");
        var client = _terminalFactory(s.TerminalUrl!, pass);
        try
        {
            var info = await client.GetInfoAsync(ct);
            _discoverDelay = _options.DiscoverMinDelay;
            _nextDiscover = DateTimeOffset.MinValue;
            if (!string.IsNullOrWhiteSpace(info.SerialNumber) && s.TerminalSerial != info.SerialNumber)
                await store.UpdateCursorAsync(st => st.TerminalSerial = info.SerialNumber, ct);
            return (client, info);
        }
        catch (TerminalException)
        {
            client.Dispose();
        }

        var serial = s.TerminalSerial;
        if (string.IsNullOrEmpty(serial) || _clock.GetUtcNow() < _nextDiscover)
            return (null, null);
        var found = await _discover(serial, pass, ct);
        if (found is null)
        {
            _nextDiscover = _clock.GetUtcNow() + _discoverDelay;
            _discoverDelay = TimeSpan.FromTicks(Math.Min(_discoverDelay.Ticks * 2, _options.DiscoverMaxDelay.Ticks));
            return (null, null);
        }
        _discoverDelay = _options.DiscoverMinDelay;
        _nextDiscover = DateTimeOffset.MinValue;
        if (found == HikTerminalClient.NormalizeUrl(s.TerminalUrl!))
            return (null, null);
        await store.UpdateCursorAsync(st => st.TerminalUrl = found, ct);
        _log($"Terminal yangi IP'da topildi va yangilandi: {found}");
        var moved = _terminalFactory(found, pass);
        try
        {
            return (moved, await moved.GetInfoAsync(ct));
        }
        catch (TerminalException)
        {
            moved.Dispose();
            return (null, null);
        }
    }

    /// <summary>
    /// Xodimni terminalga yozadi (kerak bo'lsa) va yuzini qaytaradi: birinchi yozuv (WrittenSignature yo'q) yoki yuz versiyasi
    /// eskirgan bo'lsa — serverdan yuz olinadi va yuklanadi (server bo'lmasa — faqat xodim). true — xodim yozildi.
    /// </summary>
    /// <param name="terminalFaced">Tiklashda: terminalda yuzi bor tabellar — birinchi yozuvda ularning yuzi ustiga yozilmaydi (null — tekshirilmaydi).</param>
    private async Task<bool> WriteEmployeeAsync(HikTerminalClient client, IAgentServer? server, AgentEmployee e, CancellationToken ct, IReadOnlySet<int>? terminalFaced = null)
    {
        var wrote = false;
        var firstWrite = e.WrittenSignature is null;
        if (e.NeedsTerminalWrite)
        {
            await client.UpsertUserAsync(e.EmployeeNo, e.FullName, e.IsActive, ct);
            await store.MarkEmployeeWrittenAsync(e.Id, e.Signature, ct);
            e.WrittenSignature = e.Signature;
            wrote = true;
        }
        if (server is not null && e.IsActive && (firstWrite || e.NeedsFaceWrite))
        {
            var face = await server.GetFaceAsync(e.Id, ct);
            if (face is not null && (e.FaceWrittenAt is null || e.FaceWrittenAt < face.UpdatedAt))
            {
                // Tiklash: terminalda yuz allaqachon bor (eski agent yozgan) — qayta yuklanmaydi, faqat belgilanadi.
                var keepTerminalFace = firstWrite && !e.NeedsFaceWrite && terminalFaced?.Contains(e.TabelNo) == true;
                if (!keepTerminalFace)
                    await client.UploadFaceAsync(e.EmployeeNo, Convert.FromBase64String(face.JpegBase64), ct);
                await store.MarkFaceWrittenAsync(e.Id, face.UpdatedAt, ct);
                e.FaceUpdatedAt = face.UpdatedAt;
                e.FaceWrittenAt = face.UpdatedAt;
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
    /// Tiklash: terminalda yuzi bor, agent hali yuzini yozmagan/tekshirmagan (<see cref="AgentEmployee.FaceWrittenAt"/> null) xodim —
    /// serverda yuz yo'q bo'lsa terminaldan yuklab serverga qo'yiladi; bor bo'lsa faqat belgilanadi (terminalda allaqachon bor,
    /// qayta yozilmasin). Har xodim bir marta; terminal xatosi — keyingi holat oralig'ida qayta. Qaytaradi: serverga ko'chirilgan soni.
    /// </summary>
    private async Task<int> ImportFacesAsync(IAgentServer server, HikTerminalClient client, IReadOnlyList<TerminalUser> users,
        List<AgentEmployee> employees, CancellationToken ct)
    {
        var faced = FacedTabels(users).ToHashSet();
        var (byTabel, _) = AgentAttendance.IndexByTabel(employees);
        var copied = 0;
        foreach (var e in byTabel.Values.Where(e => e.FaceWrittenAt is null && faced.Contains(e.TabelNo)))
        {
            var existing = await server.GetFaceAsync(e.Id, ct);
            if (existing is not null)
            {
                await store.MarkFaceWrittenAsync(e.Id, existing.UpdatedAt, ct);
                e.FaceUpdatedAt = e.FaceWrittenAt = existing.UpdatedAt;
                continue;
            }
            byte[]? jpeg;
            try
            {
                jpeg = await client.DownloadFaceAsync(e.EmployeeNo, ct);
            }
            catch (TerminalException ex)
            {
                _log($"Terminaldan yuzni olib bo'lmadi (tabel {e.TabelNo}): {ex.Message}");
                continue;
            }
            if (jpeg is null)
                continue; // ro'yxatda «yuz bor», lekin yuklanmadi — keyingi oraliqda qayta
            var put = await server.PutFaceAsync(e.Id, jpeg, ct);
            await store.MarkFaceWrittenAsync(e.Id, put.UpdatedAt, ct);
            e.FaceUpdatedAt = e.FaceWrittenAt = put.UpdatedAt;
            copied++;
        }
        if (copied > 0)
            _log($"Terminaldan serverga {copied} yuz ko'chirildi");
        return copied;
    }

    /// <summary>Terminaldagi serverda yo'q tabellar → serverga yangi xodim (Agent kalit faqat yangi yaratadi) → keshga.</summary>
    private async Task<AgentImportSummary?> ImportAsync(IAgentServer server, IReadOnlyList<TerminalUser> users, List<AgentEmployee> employees,
        DateTimeOffset now, CancellationToken ct)
    {
        var known = employees.Where(e => e.TabelNo > 0).Select(e => e.TabelNo).ToHashSet();
        var seen = new HashSet<int>();
        var toCreate = new List<EmployeeDto>();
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
        }
        if (toCreate.Count > 0)
        {
            var put = await server.PutEmployeesAsync(toCreate, ct);
            if (put.Skipped > 0)
                _log($"Server {put.Skipped} ta tabelni qabul qilmadi (band yoki mavjud) — keyingi pull'da aniqlanadi");
            await store.UpsertEmployeesAsync(toCreate, ct);
            // Terminalda allaqachon bor — qayta yozilmaydi.
            foreach (var d in toCreate)
                await store.MarkEmployeeWrittenAsync(d.Id, new AgentEmployee { TabelNo = ServerClient.ParseTabelNo(d.TabelNo) ?? 0, FullName = d.FullName, IsActive = true }.Signature, ct);
            _log($"Terminaldan xodim importi: yangi {toCreate.Count}, bor {existing}, o'tkazildi {skipped}");
            _employeesDue = true; // server Id/UpdatedAt bilan qaytaradi
        }
        return toCreate.Count > 0 || existing > 0 || skipped > 0 ? new AgentImportSummary(toCreate.Count, existing, skipped) : null;
    }

    /// <summary>Bitta buyruq: bajaradi, natijani serverga yozadi, jurnalga. true — Done.</summary>
    private async Task<bool> RunCommandAsync(IAgentServer server, HikTerminalClient client, TerminalCommandDto cmd, List<AgentEmployee> employees, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        await store.LogCommandAsync(new AgentCommandLog { Id = cmd.Id, Type = cmd.Type, EmployeeId = cmd.EmployeeId, ReceivedAt = now }, ct);
        string? error = null;
        string? result = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.CommandTimeout);
        try
        {
            result = await ExecuteAsync(server, client, cmd, employees, cts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TerminalException or HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or FormatException or ServerException)
        {
            error = ex is OperationCanceledException ? "Vaqt tugadi" : ex.Message;
        }
        var finished = _clock.GetUtcNow();
        await server.PostCommandResultAsync(cmd.Id, new TerminalCommandResultRequest(error, result), ct);
        await store.LogCommandAsync(new AgentCommandLog { Id = cmd.Id, Type = cmd.Type, EmployeeId = cmd.EmployeeId, ReceivedAt = now, FinishedAt = finished, Done = error is null, Error = error }, ct);
        _log(error is null ? $"Buyruq bajarildi: {cmd.Type}" : $"Buyruq xato: {cmd.Type} — {error}");
        return error is null;
    }

    private async Task<string?> ExecuteAsync(IAgentServer server, HikTerminalClient client, TerminalCommandDto cmd, List<AgentEmployee> employees, CancellationToken ct)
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
                await store.MarkEmployeeWrittenAsync(e.Id, e.Signature, ct);
                await store.MarkFaceWrittenAsync(e.Id, _clock.GetUtcNow(), ct);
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
                await store.MarkEmployeeWrittenAsync(e.Id, e.Signature, ct);
                await store.MarkFaceWrittenAsync(e.Id, _clock.GetUtcNow(), ct);
                return null;
            }
            case TerminalCommandType.DeleteUser:
            {
                var e = Employee();
                await client.DeleteUserAsync(e.EmployeeNo, ct);
                // Xodim o'zgarmaguncha qayta yozilmaydi (imzo saqlanadi), yuz belgisi tozalanadi.
                await store.MarkEmployeeWrittenAsync(e.Id, e.Signature, ct);
                await store.RunAsync(async db =>
                {
                    if (await db.Employees.FindAsync([e.Id], ct) is { } row)
                    {
                        row.FaceWrittenAt = null;
                        await db.SaveChangesAsync(ct);
                    }
                }, ct);
                return null;
            }
            case TerminalCommandType.PushAll:
            {
                await store.ResetTerminalWritesAsync(ct);
                var faces = 0;
                foreach (var e in employees.Where(x => x.TabelNo > 0))
                {
                    var fresh = new AgentEmployee { Id = e.Id, TabelNo = e.TabelNo, FullName = e.FullName, IsActive = e.IsActive, UpdatedAt = e.UpdatedAt };
                    await WriteEmployeeAsync(client, server, fresh, ct);
                    if (fresh.FaceWrittenAt is not null)
                        faces++;
                }
                return $"{employees.Count(x => x.TabelNo > 0)}/{faces}";
            }
            case TerminalCommandType.SetMode:
            {
                var requireConfirm = ParseBoolPayload(cmd.PayloadBase64); // base64 ichida UTF-8 "true"/"false" (yoki ochiq matn)
                await client.SetAttendanceModeAsync(requireConfirm, ct);
                await client.SetAttendanceKeysAsync(requireConfirm, ct);
                await store.UpdateCursorAsync(st => st.TerminalRequireConfirm = requireConfirm, ct);
                _requireConfirm = requireConfirm;
                _nextStatusAt = DateTimeOffset.MinValue; // rejim o'zgardi — holat darhol serverga
                return null;
            }
            case TerminalCommandType.WipeUsers:
            {
                var users = await client.ListUsersAsync(ct);
                foreach (var u in users)
                    await client.DeleteUserAsync(u.EmployeeNo, ct);
                await store.ResetTerminalWritesAsync(ct); // keyingi tick faol xodimlarni qayta yozadi (yuzsiz)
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

    private async Task PublishStatusAsync(AgentState s, bool terminalConnected, string? terminalError, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var zone = TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var dayStart = new DateTimeOffset(localNow.Date, localNow.Offset);
        var status = new AgentStatus
        {
            Language = s.Language,
            TerminalEnabled = s.TerminalEnabled,
            TerminalConnected = terminalConnected,
            LastPollAt = _lastPollAt,
            TerminalError = terminalError,
            TodayEvents = await store.CountEventsSinceAsync(dayStart, ct),
            ServerConfigured = s.ServerConfigured,
            LastSyncAt = s.LastSyncAt,
            SyncError = _syncError,
            Realtime = _realtime.State,
            UpdatedAt = now,
        };
        Volatile.Write(ref _status, status);
        StatusChanged?.Invoke(status);
    }

    /// <summary>Keyingi tick'gacha pauza: buyruq kutilayotgan yoki hub uzilgan bo'lsa — qisqa (5 s), aks holda PollInterval; Wake uzadi.</summary>
    private TimeSpan Delay()
    {
        var s = store.State;
        if (s.ServerConfigured && (_pendingCommands || _realtime.State != RealtimeState.Connected))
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
