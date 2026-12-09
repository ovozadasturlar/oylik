using System.Text.Json;
using System.Text.Json.Serialization;

namespace Oylik.Contracts;

// TZ 6-bo'lim. Server pul ma'lumotini SAQLAMAYDI va UZATMAYDI — bu yerda summa maydonlari bo'lmasligi kerak.

public enum AttendanceType
{
    In = 0,   // Keldi
    Out = 1,  // Ketdi
}

// ---------- O'rnatma (desktop) ----------

/// <summary>
/// POST /api/installations. <paramref name="InstallationId"/> — desktopning o'z "Kompyuter ID"si (AppSettings.InstallationId);
/// server shu Id bilan ro'yxatga oladi (null bo'lsa — yangi Id beradi). Bu Id serverda allaqachon bo'lsa → 409 Conflict.
/// </summary>
public sealed record RegisterInstallationRequest(string Name, string RegistrationKey, Guid? InstallationId = null);

/// <summary><paramref name="AdminPassword"/> — Bosqich 7: yangi o'rnatmada yaratilgan <c>admin</c> hisobining bir martalik paroli (faqat shu javobda; tiklashda null).</summary>
public sealed record RegisterInstallationResponse(Guid InstallationId, string ApiKey, string? AdminPassword = null);

/// <summary>POST /api/installations/{id}/pairing-codes → 6 xonali kod, 10 daqiqa.</summary>
public sealed record PairingCodeResponse(string Code, DateTimeOffset ExpiresAt);

// ---------- Ko'p-zavod: mavjud o'rnatmaga ulanish (Bosqich 3) ----------

/// <summary>
/// POST /api/installations/{id}/join-codes (desktop, X-Api-Key) → 6 xonali ULANISH kodi, 10 daqiqa, bir martalik.
/// Telefon bog'lash kodidan farqli (uni desktop ApiKey olishga ishlatib bo'lmaydi va aksincha).
/// Ikkinchi zavod desktopi shu kod bilan o'sha o'rnatmaga ulanadi.
/// </summary>
public sealed record JoinCodeResponse(string Code, DateTimeOffset ExpiresAt, ClientKind Kind = ClientKind.Desktop);

/// <summary>
/// POST join-codes tanasi (ixtiyoriy; yo'q — Desktop): kalit turi kodni YARATUVCHI tomonidan belgilanadi va kodga yoziladi.
/// JOIN so'rovidagi <see cref="JoinInstallationRequest.Kind"/> kodnikidan farq qilsa — 400 (agent kodi bilan desktop kaliti olinmaydi).
/// </summary>
public sealed record CreateJoinCodeRequest(ClientKind Kind = ClientKind.Desktop);

/// <summary>
/// POST /api/installations/join (kalitsiz; kod bilan himoyalangan, urinishlar cheklangan). Ikkinchi mashina mavjud
/// <paramref name="InstallationId"/> ga <paramref name="Code"/> orqali ulanadi va O'ZINING alohida ApiKey'ini oladi
/// (bitta kalit ulashilmaydi — har mashina o'zinikini oladi, birini o'chirish ikkinchisiga ta'sir qilmaydi).
/// Xatolar: 400 — kod/Id noto'g'ri, 409 — ishlatilgan, 410 — muddati o'tgan, 429 — urinishlar limiti.
/// </summary>
/// <summary>Kalit kimga beriladi (Bosqich 5 zanjir). JSON'da yo'q bo'lsa — <see cref="Desktop"/> (eski klientlar).</summary>
public enum ClientKind
{
    /// <summary>Desktop: to'liq (xodimlar, davomat, buyruq berish, kodlar, qurilmalar).</summary>
    Desktop = 1,
    /// <summary>Agent (terminal ko'prigi): employees GET + faqat YANGI tabel PUT, events POST, buyruqlarni olish/natija, terminal holati, hub.</summary>
    Agent = 2,
}

/// <param name="MachineId">0.3.4: kompyuterning doimiy, xeshlangan identifikatori (<c>MachineIdentity</c>; Windows MachineGuid'dan,
/// xom qiymat yuborilmaydi). Server shu o'rnatmada shu turdagi (desktop/agent) shu kompyuterning eski faol kalitlarini bekor qiladi —
/// qayta ulanish dublikat yaratmaydi. null — eski klient yoki aniqlab bo'lmadi (kalit nomi bo'yicha moslanadi).</param>
public sealed record JoinInstallationRequest(Guid InstallationId, string Code, string Name, ClientKind Kind = ClientKind.Desktop,
    string? MachineId = null);

/// <summary>
/// POST /api/installations/join javobi. <paramref name="TabelBase"/> — bu mashina yangi xodim yaratganda tabel raqamlarini
/// SHU qiymatdan boshlab beradi (lokal NextTabelNo = max(TabelBase, shu diapazondagi lokal max)+1). Server har ulanuvchi
/// mashinaga bir-biriga xalal bermaydigan diapazon beradi (masalan asosiy 1.., 2-mashina 1000001.., 3-mashina 2000001..),
/// shunda ikki zavod mustaqil (oflayn ham) xodim qo'shsa tabel to'qnashmaydi. Monoton — join sanagichi kamaymaydi.
/// </summary>
public sealed record JoinInstallationResponse(Guid InstallationId, string ApiKey, int TabelBase);

/// <summary>
/// Desktop ko'rsatadigan QR ichidagi JSON: {"server":"https://…","installationId":"…","code":"482913","localServer":"http://192.168.1.19:5000"}.
/// <paramref name="Server"/> — har joydan ishlaydigan manzil (global URL; faqat LAN sozlangan bo'lsa — LAN manzili),
/// eski ilovalar faqat shuni o'qiydi. <paramref name="LocalServer"/> — ikkala manzil sozlanganda LAN manzili: avval shunga
/// urinish, ulanmasa <paramref name="Server"/> ga o'tish. Ikkalasi bir xil serverga (bitta baza) qaraydi.
/// </summary>
public sealed record PairingQrPayload(string Server, Guid InstallationId, string Code, string? LocalServer = null);

// ---------- Telefon ----------

/// <summary>
/// POST /api/devices/pair. QR'dan bog'lanishda <paramref name="InstallationId"/> beriladi; qo'lda (TZ: "URL + kod") — null,
/// server o'rnatmani faol (muddati o'tmagan, ishlatilmagan) kod bo'yicha o'zi topadi. Endpoint urinishlar soni bo'yicha cheklanadi.
/// </summary>
/// <param name="HardwareId">0.3.5: telefonning doimiy, xeshlangan identifikatori (Android ANDROID_ID'dan SHA-256, 32 kichik hex; xom qiymat
/// yuborilmaydi). Bitta telefon — bitta qator (foydalanuvchi qarori, 2026-12-09): shu o'rnatmada shu identifikatorli qator (faol yoki uzilgan)
/// bo'lsa, yangisi yaratilmaydi — o'sha qator qayta bog'lanadi (yangi token, nom, <c>PairedAt</c> = bog'langan vaqt, faol). null — eski ilova
/// yoki aniqlab bo'lmadi (telefon nomi foydalanuvchi kiritadi — nom bo'yicha moslanmaydi).</param>
/// <param name="PreviousToken">0.3.5: telefonda saqlangan eski token (bo'lsa). Server uni shu o'rnatmadagi qatorga moslasa — o'sha qator qayta
/// bog'lanadi va identifikatorsiz eski (v12 gacha) qatorga <paramref name="HardwareId"/> yoziladi. Token — egalik isboti; nom bo'yicha emas.</param>
public sealed record PairDeviceRequest(Guid? InstallationId, string Code, string DeviceName, string? HardwareId = null, string? PreviousToken = null);

/// <summary>InstallationId — qaysi o'rnatmaga ulangani (qo'lda bog'lashda telefon uni faqat shu javobdan biladi).</summary>
public sealed record PairDeviceResponse(Guid DeviceId, string DeviceToken, Guid InstallationId);

/// <summary>GET /api/devices (desktop, X-Api-Key) — bog'langan qurilmalar ro'yxati (TZ 5.6, status qatori).</summary>
/// <param name="IsTerminal">0.3.5: voqea manbasi terminal (agent yaratgan terminal qatori yoki eski bazadan ko'chirishdagi «Terminal
/// (ko'chirilgan)») — telefon emas; desktop «Telefonlar» ro'yxatida ko'rsatilmaydi. Davomat manba nomi o'zgarmaydi.</param>
public sealed record DeviceDto(Guid Id, string Name, DateTimeOffset PairedAt, DateTimeOffset? LastSeenAt, bool IsActive, bool IsTerminal = false);

// ---------- Xodimlar ----------

/// <summary>
/// PUT /api/employees (desktop, to'liq ro'yxat, upsert) · GET /api/employees?updatedSince= (telefon).
/// updatedSince — ISO 8601 "O" format, URL-encoded; javob — o'ralmagan massiv EmployeeDto[].
/// </summary>
/// <remarks>
/// <paramref name="MaxShiftMinutes"/> — juftlik (Keldi→Ketdi) chegarasi shu xodim uchun (H14): jadval bo'yicha xodimda eng uzun
/// smena + 4 soat (sutkalik → 28 soat); null — <see cref="Api.DefaultMaxShift"/> (16 soat). Telefon "Ichkarida" holatini shunga qarab
/// aniqlaydi. Pul ma'lumoti emas.
/// </remarks>
/// <remarks><paramref name="TabelNo"/> (Bosqich 3) — doimiy tabel raqami; ko'p-zavodda terminal xodimni shu bo'yicha
/// taniydi. Pull/push'da ko'chadi, shunda ikkala zavod terminali bir xil tabelni ishlatadi. null — eski/berilmagan.</remarks>
public sealed record EmployeeDto(Guid Id, string FullName, string? Note, bool IsActive, DateTimeOffset UpdatedAt, int? MaxShiftMinutes = null, string? TabelNo = null);

// ---------- Davomat ----------

/// <summary>Voqea. <see cref="Id"/> telefonda yaratiladi — idempotentlik kaliti.</summary>
public sealed record AttendanceEventDto(
    Guid Id,
    Guid EmployeeId,
    AttendanceType Type,
    DateTimeOffset OccurredAt,
    Guid? DeviceId);

/// <summary>
/// POST /api/attendance/events (batch) javobi. Telefon (Bearer) va desktop (X-Api-Key, DeviceId = null — A11 qo'lda kiritilgan) chaqira oladi.
/// </summary>
public sealed record PostEventsResponse(IReadOnlyList<Guid> Accepted, IReadOnlyList<Guid> Duplicate);

/// <summary>POST /api/attendance/events/{id}/void</summary>
public sealed record VoidEventRequest(string Reason);

/// <summary>
/// GET /api/attendance/events?sinceSeq=&amp;limit= — serverdagi voqea. <see cref="Seq"/> — o'zgarish kursori: voqea yaratilganda
/// VA bekor qilinganda yangi (kattaroq) Seq oladi, shuning uchun bekor qilish ham sinceSeq orqali boshqa qurilmalarga yetadi.
/// </summary>
public sealed record ServerEventDto(
    long Seq,
    Guid Id,
    Guid EmployeeId,
    AttendanceType Type,
    DateTimeOffset OccurredAt,
    Guid? DeviceId,
    DateTimeOffset ReceivedAt,
    bool IsVoided,
    DateTimeOffset? VoidedAt,
    string? VoidReason);

public sealed record EventsPageResponse(IReadOnlyList<ServerEventDto> Events, long LastSeq);

/// <summary>
/// GET /api/health (anonim). 6.1: <paramref name="ServerId"/> — serverning bazada saqlanadigan doimiy kimligi (klient eslab qoladi,
/// boshqa ID qaytargan manzil o'lik); <paramref name="LanPort"/> — serverning LAN'dagi porti (compose <c>Server__LanPort</c>) — klient
/// shu portda /24 ni qidiradi. Eski server ikkalasini qaytarmaydi (null).
/// </summary>
/// <summary><paramref name="Protocol"/> — Bosqich 7: API v2 protokoli (<see cref="V2.ApiV2.Protocol"/>); null — eski server (v1).</summary>
public sealed record HealthResponse(string Status, DateTimeOffset ServerTime, string Version, Guid? ServerId = null, int? LanPort = null, int? Protocol = null);

// ---------- Terminal zanjiri (Desktop → Server → Agent → Terminal) — Bosqich 5 ----------
// Desktop terminalga TO'G'RIDAN-TO'G'RI ulanmaydi: buyruq beradi, server navbatga yozadi (Nudge(Commands)), agent
// bajaradi va natijani qaytaradi; agent terminal holatini serverga yozib turadi, desktop faqat o'qiydi.

/// <summary>Agent terminalda bajaradigan buyruq turlari.</summary>
public enum TerminalCommandType
{
    /// <summary>Terminal kamerasi bilan yuz olish → natija JPEG (<see cref="TerminalCommandDto.ResultBase64"/>); serverda EmployeeFace saqlanadi.</summary>
    CaptureFace = 1,
    /// <summary>Desktopdan rasm (<see cref="CreateTerminalCommandRequest.PayloadBase64"/> JPEG) → terminalga yuklash; serverda EmployeeFace saqlanadi.</summary>
    UploadFace = 2,
    /// <summary>Xodimni terminaldan o'chirish (employeeNo = tabel).</summary>
    DeleteUser = 3,
    /// <summary>Barcha faol xodimlarni (va serverdagi yuzlarini) terminalga qayta yozish — idempotent.</summary>
    PushAll = 4,
    /// <summary>Davomat rejimi: Payload = "true"/"false" (ekranda Kelish/Ketish tanlansinmi).</summary>
    SetMode = 5,
    /// <summary>Terminal xotirasini tozalash (barcha foydalanuvchi/yuz). Faqat Admin; desktop tasdiq so'raydi.</summary>
    WipeUsers = 6,
}

public enum TerminalCommandStatus
{
    Pending = 0,
    Running = 1,
    Done = 2,
    Failed = 3,
}

/// <summary>POST /api/terminal/commands (desktop, X-Api-Key). <paramref name="EmployeeId"/> — CaptureFace/UploadFace/DeleteUser uchun.</summary>
/// <remarks><paramref name="TargetAgentId"/> — ko'p-zavod: buyruq qaysi agent (= qaysi terminal) uchun; agent Id = uning ApiKey Id'si
/// (<see cref="TerminalStatusDto.AgentId"/>). null — istalgan agent (bitta agent bo'lsa shu yetadi).</remarks>
public sealed record CreateTerminalCommandRequest(TerminalCommandType Type, Guid? EmployeeId = null, string? PayloadBase64 = null, Guid? TargetAgentId = null);

/// <summary>
/// Buyruq holati. Desktop: GET /api/terminal/commands?since= (o'zinikilarni kuzatadi, Nudge(Commands) kelganda qayta o'qiydi).
/// Agent: GET /api/terminal/commands?pending=true → bajaradi → POST …/{id}/result. Kutish chegarasi — <see cref="Api.CaptureFaceTimeout"/>.
/// </summary>
public sealed record TerminalCommandDto(
    Guid Id,
    TerminalCommandType Type,
    Guid? EmployeeId,
    TerminalCommandStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt = null,
    string? Error = null,
    /// <summary>CaptureFace natijasi (JPEG) — desktop ko'rsatadi; boshqa turlarda null. Payload (UploadFace rasmi) faqat agentga beriladi.</summary>
    string? ResultBase64 = null,
    string? PayloadBase64 = null,
    /// <summary>Oxirgi o'zgarish (server qo'yadi) — desktop ?since= kursori uchun.</summary>
    DateTimeOffset? UpdatedAt = null,
    /// <summary>Qaysi agentga mo'ljallangan (null — istalgan). Agent faqat o'ziniki yoki null bo'lganlarini oladi.</summary>
    Guid? TargetAgentId = null);

/// <summary>POST /api/terminal/commands/{id}/result (agent). <paramref name="Error"/> null — Done, aks holda Failed.</summary>
public sealed record TerminalCommandResultRequest(string? Error = null, string? ResultBase64 = null);

/// <summary>
/// PUT /api/terminal/status (agent, har <see cref="Api.TerminalStatusInterval"/>) / GET (desktop). Server <see cref="ReportedAt"/> ni o'zi qo'yadi;
/// desktop «Terminal» sahifasida faqat o'qiydi. <paramref name="FacedTabels"/> — terminalda yuzi bor tabel raqamlari.
/// </summary>
public sealed record TerminalStatusDto(
    bool Online,
    string? Serial,
    string? Address,
    string? Model,
    string? Error,
    DateTimeOffset? LastPollAt,
    int UserCount,
    IReadOnlyList<int> FacedTabels,
    string AgentName,
    string AgentVersion,
    DateTimeOffset? ReportedAt = null,
    /// <summary>Agent Id = uning ApiKey Id'si (server qo'yadi). Ko'p-zavodda har agent (terminal) o'z holatini yozadi; GET ro'yxat qaytaradi.</summary>
    Guid? AgentId = null,
    /// <summary>Terminalning joriy davomat rejimi (agent o'qiydi): true — ekranda Kelish/Ketish tanlanadi; null — noma'lum (terminal oflayn).</summary>
    bool? RequireConfirm = null);

/// <summary>
/// GET/PUT /api/employees/{id}/face — xodim yuz rasmi (JPEG) serverda; terminal almashsa PushAll qayta yozadi. Desktop ko'rsatadi, agent oladi.
/// Tiklash: agent ham PUT qila oladi (terminaldagi yuz → server), lekin serverda yuz bo'lsa ustiga yozilmaydi — 200 va mavjud yuz qaytadi;
/// desktop PUT'i har doim ustiga yozadi.
/// </summary>
public sealed record EmployeeFaceDto(Guid EmployeeId, string JpegBase64, DateTimeOffset UpdatedAt);

// ---------- Real-time (SignalR "nudge-then-sync") — Bosqich 4 ----------

/// <summary>Qaysi ma'lumot o'zgargani — klient shu bo'yicha (yoki hammasini) sinxronlaydi.</summary>
public enum SyncTopic
{
    All = 0,
    Events = 1,
    Employees = 2,
    Devices = 3,
    /// <summary>Bosqich 5: terminal buyruqlari navbati o'zgardi (yangi buyruq — agentga; natija — desktopga).</summary>
    Commands = 4,
    /// <summary>Bosqich 5: terminal holati yangilandi (agent yozdi — desktop qayta o'qiydi).</summary>
    Terminal = 5,
    /// <summary>Bosqich 7: oylik (oy/qator/avans) o'zgardi — <see cref="SyncNudge.Id"/> = PeriodId.</summary>
    Payroll = 6,
    Schedules = 7,
    Settings = 8,
    Users = 9,
    /// <summary>Bosqich 8: terminallar ro'yxati/holati (agent yozdi).</summary>
    Terminals = 10,
    Audit = 11,
}

/// <summary>
/// SignalR "turtki": server o'rnatma guruhiga "o'zgarish bor" deb bildiradi; klient HAQIQIY ma'lumotni odatdagi HTTP
/// kursor-sinxron bilan oladi (local-first, kursorli — transport uzilsa ham hech narsa yo'qolmaydi, faqat kechikadi).
/// SignalR bu yerda yagona aloqa EMAS — tezlashtiruvchi; u yo'q bo'lsa adaptiv polling xuddi shu sinxronni chaqiradi.
/// Ixtiyoriy <paramref name="Seq"/> — so'nggi voqea kursori (klient allaqachon shundan yangiroq bo'lsa, o'tkazib yuborishi mumkin).
/// </summary>
public sealed record SyncNudge(SyncTopic Topic, long? Seq = null, Guid? Id = null);

/// <summary>SignalR hub metod nomlari. Hozircha faqat server → klient (nudge); ma'lumot hubда tashilmaydi.</summary>
public static class SyncHubMethods
{
    /// <summary>Server klientда chaqiradigan metod: argument — <see cref="SyncNudge"/>.</summary>
    public const string Nudge = "Nudge";
    /// <summary>Klient serverda chaqiradigan metod (argumentsiz): hub ulanishi guruhga qo'shilganidan keyin qaytadi — klient shundan keyin
    /// «Connected» deb hisoblaydi, ulanish va guruhga qo'shilish orasidagi turtki yo'qolmaydi.</summary>
    public const string Ready = "Ready";
}

// ---------- Umumiy ----------

public static class Api
{
    public const string ApiKeyHeader = "X-Api-Key";

    /// <summary>
    /// 0.3.5: telefon har so'rovida (Bearer token bilan) o'z <see cref="PairDeviceRequest.HardwareId"/> qiymatini shu sarlavhada yuboradi.
    /// Token qatorida identifikator yo'q bo'lsa (v12 dan v13 ga ustidan yangilangan telefon) — server uni yozadi; keyingi qayta bog'lash o'sha qatorga
    /// tushadi. Qatorda boshqa identifikator bo'lsa yoki shu o'rnatmada boshqa qator shu identifikatorga ega bo'lsa — o'zgartirilmaydi. Noto'g'ri format — e'tiborsiz.
    /// </summary>
    public const string HardwareIdHeader = "X-Oylik-Hardware-Id";
    public const int PairingCodeLength = 6;
    public static readonly TimeSpan PairingCodeLifetime = TimeSpan.FromMinutes(10);
    public const int MaxEventsPageSize = 500;

    /// <summary>A10: bir xodim uchun bir xil turdagi voqea shu oraliqda takrorlansa — qabul qilinmaydi (telefonda).</summary>
    public static readonly TimeSpan DuplicateTapWindow = TimeSpan.FromMinutes(2);

    /// <summary>A12: ReceivedAt − OccurredAt shundan oshsa — ogohlantirish (rad etilmaydi).</summary>
    public static readonly TimeSpan ClockSkewWarning = TimeSpan.FromMinutes(10);

    /// <summary>A2: juftlik chegarasi (jadvalsiz xodim). Jadval bo'yicha xodimda — EmployeeDto.MaxShiftMinutes (H14).</summary>
    public static readonly TimeSpan DefaultMaxShift = TimeSpan.FromHours(16);

    /// <summary>H14: jadval bo'yicha xodimda juftlik chegarasi = eng uzun smena + shu zaxira.</summary>
    public static readonly TimeSpan ShiftPairingSlack = TimeSpan.FromHours(4);

    /// <summary>Ikki manzil: LAN manzili shu vaqt ichida javob bermasa — global manzilga o'tiladi.</summary>
    public static readonly TimeSpan LocalServerProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Global manzilda ishlayotganda LAN manzili qayta shu oraliqda tekshiriladi (Wi-Fi'ga qaytilganda tezroq yo'lga o'tish).</summary>
    public static readonly TimeSpan LocalServerRecheckInterval = TimeSpan.FromMinutes(5);

    /// <summary>6.1: ulanish o'rnatilish chegarasi — shu vaqtda ulanmasa «ulanish o'rnatilmadi» (zaxiraga o'tish sababi).</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>6.1: zaxira (global) manzilda turganda asosiy (lokal) manzil fonda shu oraliqda qayta tekshiriladi.</summary>
    public static readonly TimeSpan PrimaryRecheckInterval = TimeSpan.FromSeconds(30);

    /// <summary>6.1: manzilni o'zi topish — har bir /24 manzilga health so'rovi chegarasi.</summary>
    public static readonly TimeSpan DiscoveryProbeTimeout = TimeSpan.FromSeconds(1);

    /// <summary>6.1: yo'nalishdan kelib chiqqan qidiruv ko'pi bilan shu oraliqda bir marta (doimiy fon skani yo'q).</summary>
    public static readonly TimeSpan DiscoveryMinInterval = TimeSpan.FromMinutes(5);

    /// <summary>Bosqich 5: desktop CaptureFace natijasini shuncha kutadi (agent hub uzilganda 5 s polling bilan oladi).</summary>
    public static readonly TimeSpan CaptureFaceTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Bosqich 5: agent — hub uzilgan yoki Pending buyruq bo'lsa, navbatni shu oraliqda so'raydi.</summary>
    public static readonly TimeSpan CommandPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>Bosqich 5: agent terminal holatini serverga shu oraliqda yozadi (o'zgarishda darhol).</summary>
    public static readonly TimeSpan TerminalStatusInterval = TimeSpan.FromSeconds(60);

    public static class Routes
    {
        public const string Installations = "/api/installations";
        public static string PairingCodes(Guid installationId) => $"/api/installations/{installationId}/pairing-codes";
        /// <summary>Bosqich 3: POST (desktop, X-Api-Key) — ikkinchi mashina uchun ulanish kodi.</summary>
        public static string JoinCodes(Guid installationId) => $"/api/installations/{installationId}/join-codes";
        /// <summary>Bosqich 3: POST (kalitsiz, kod bilan) — mavjud o'rnatmaga ulanib ApiKey olish.</summary>
        public const string JoinInstallation = "/api/installations/join";
        /// <summary>POST (telefon). Xatolar: 400 — kod noto'g'ri, 409 — kod allaqachon ishlatilgan, 410 — muddati o'tgan, 429 — urinishlar limiti.</summary>
        public const string PairDevice = "/api/devices/pair";
        public const string Devices = "/api/devices";
        /// <summary>POST (desktop, X-Api-Key) — telefonni uzish: token bekor qilinadi.</summary>
        public static string DeactivateDevice(Guid id) => $"/api/devices/{id}/deactivate";
        public const string Employees = "/api/employees";
        public const string Events = "/api/attendance/events";
        public static string VoidEvent(Guid id) => $"/api/attendance/events/{id}/void";
        public const string Health = "/api/health";
        /// <summary>Bosqich 4: real-time nudge huby (SignalR). Klient ApiKey'ni `access_token` query orqali beradi; server
        /// uni o'rnatma guruhiga qo'shadi va o'zgarishda <see cref="SyncHubMethods.Nudge"/> ni chaqiradi.</summary>
        public const string SyncHub = "/hubs/sync";
        /// <summary>Bosqich 5: POST (desktop) — yangi buyruq; GET (desktop: ?since=, agent: ?pending=true) — ro'yxat.</summary>
        public const string TerminalCommands = "/api/terminal/commands";
        /// <summary>Bosqich 5: POST (agent) — buyruq natijasi (<see cref="TerminalCommandResultRequest"/>).</summary>
        public static string TerminalCommandResult(Guid id) => $"/api/terminal/commands/{id}/result";
        /// <summary>Bosqich 5: PUT (agent — o'z holati, kalit bo'yicha) / GET (desktop) — <b>ro'yxat</b> <see cref="TerminalStatusDto"/>
        /// (har agent/terminal bir qator; ko'p-zavod). Bitta agent bo'lsa — bitta element.</summary>
        public const string TerminalStatus = "/api/terminal/status";
        /// <summary>Bosqich 5: GET (agent/desktop) / PUT (server o'zi CaptureFace/UploadFace dan yozadi; desktop ham yuklay oladi) — <see cref="EmployeeFaceDto"/>.</summary>
        public static string EmployeeFace(Guid id) => $"/api/employees/{id}/face";
    }

    /// <summary>Barcha tomonlar bir xil JSON sozlamalaridan foydalanadi (camelCase, enum — matn).</summary>
    public static JsonSerializerOptions Json { get; } = CreateJson();

    private static JsonSerializerOptions CreateJson()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }
}
