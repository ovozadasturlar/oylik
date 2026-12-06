using System.Text.Json;

namespace Oylik.Contracts.V2;

// ---------- API v2 — server-markaziy Oylik (Bosqich 7). Dizayn: docs/api-v2.md ----------
// Desktop yupqa klient: hamma ma'lumot serverda, qoidalar (TZ §4) serverda. Telefon (APK) v1 da qoladi va v2 ga kirolmaydi.

/// <summary>Protokol, yo'llar va chegaralar. Klient <see cref="Protocol"/> ni <c>/api/health</c> dagi <c>protocol</c> bilan solishtiradi.</summary>
public static class ApiV2
{
    public const int Protocol = 2;
    public const string Prefix = "/api/v2";
    /// <summary>Foydalanuvchi sessiyasi: <c>Authorization: Bearer &lt;token&gt;</c> (o'rnatma kaliti <see cref="Api.ApiKeyHeader"/> bilan birga).</summary>
    public const string BearerScheme = "Bearer";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    public const int MaxPageSize = 500;
    public const int MaxTerminals = 10;
    public const int MaxTerminalNameLength = 40;
    public const int MinPasswordLength = 4;

    public static class Routes
    {
        // Kirish, hisoblar
        public const string Login = Prefix + "/auth/login";
        public const string Logout = Prefix + "/auth/logout";
        public const string Users = Prefix + "/users";
        public static string User(Guid id) => $"{Users}/{id}";
        public static string UserPassword(Guid id) => $"{Users}/{id}/password";
        public const string Sessions = Prefix + "/sessions";
        public static string Session(Guid id) => $"{Sessions}/{id}";

        // Oylik
        public const string Periods = Prefix + "/periods";
        public static string Period(Guid id) => $"{Periods}/{id}";
        public static string ClosePeriod(Guid id) => $"{Periods}/{id}/close";
        public static string ReopenPeriod(Guid id) => $"{Periods}/{id}/reopen";
        public static string Line(Guid periodId, Guid employeeId) => $"{Periods}/{periodId}/lines/{employeeId}";
        public static string CopyAttendance(Guid periodId) => $"{Periods}/{periodId}/copy-attendance";
        public static string PeriodAdvances(Guid periodId) => $"{Periods}/{periodId}/advances";
        public static string Advance(Guid id) => $"{Prefix}/advances/{id}";
        public static string Sheet(Guid periodId) => $"{Periods}/{periodId}/sheet";
        public static string Export(Guid periodId) => $"{Periods}/{periodId}/export";
        public const string Import = Prefix + "/import";

        // Xodimlar, tarmoqlar, jadvallar, sozlamalar
        public const string Employees = Prefix + "/employees";
        public static string Employee(Guid id) => $"{Employees}/{id}";
        public static string EmployeeFace(Guid id) => $"{Employees}/{id}/face";
        public static string EmployeeSchedule(Guid id) => $"{Employees}/{id}/schedule";
        public static string EmployeeDay(Guid id, DateOnly date) => $"{Employees}/{id}/days/{date:yyyy-MM-dd}";
        public const string Branches = Prefix + "/branches";
        /// <summary>PATCH — nom/tartib; DELETE — xodimi yo'q tarmoq (xodimi bo'lsa 409 VALIDATION: avval xodimlarni boshqa tarmoqqa).</summary>
        public static string Branch(Guid id) => $"{Branches}/{id}";
        public const string Schedules = Prefix + "/schedules";
        public static string Schedule(Guid id) => $"{Schedules}/{id}";
        public const string Settings = Prefix + "/settings";

        // Davomat
        public const string Attendance = Prefix + "/attendance";
        public const string AttendanceDay = Prefix + "/attendance/day";
        public const string AttendanceToday = Prefix + "/attendance/today";
        public const string AttendancePending = Prefix + "/attendance/pending";
        public const string AttendanceEvents = Prefix + "/attendance/events";
        public static string VoidEvent(Guid id) => $"{AttendanceEvents}/{id}/void";
        public const string Audit = Prefix + "/audit";

        // Terminallar va agent (Bosqich 8)
        public const string Terminals = Prefix + "/terminals";
        public const string TerminalStatus = Prefix + "/terminals/status";
        public const string TerminalTaps = Prefix + "/terminal/taps";
        public const string TerminalCommands = Prefix + "/terminal/commands";
        public static string TerminalCommandResult(Guid id) => $"{TerminalCommands}/{id}/result";

        // Boshqaruv
        public const string ImportLegacy = Prefix + "/admin/import-legacy";
        /// <summary>POST (kalitsiz, ro'yxatdan o'tish kaliti bilan): mavjud o'rnatmada admin hisobi yo'q bo'lsa yaratadi, bo'lsa parolini tiklaydi.</summary>
        public const string AdminBootstrap = Prefix + "/admin/bootstrap";
        public const string AdminSummary = Prefix + "/admin/summary";
    }
}

/// <summary>ProblemDetails <c>code</c> qiymatlari (docs/api-v2.md §1).</summary>
public static class ProblemCodes
{
    public const string NoPermission = "NO_PERMISSION";
    public const string PeriodClosed = "PERIOD_CLOSED";
    public const string PeriodOpenExists = "PERIOD_OPEN_EXISTS";
    public const string RowConflict = "ROW_CONFLICT";
    public const string Validation = "VALIDATION";
    public const string NotFound = "NOT_FOUND";
    public const string ProtocolMismatch = "PROTOCOL_MISMATCH";
    public const string SessionExpired = "SESSION_EXPIRED";
    public const string EmployeeHasHistory = "EMPLOYEE_HAS_HISTORY";
    public const string LineNotEmpty = "LINE_NOT_EMPTY";
    public const string TerminalOwned = "TERMINAL_OWNED";
    public const string InstallationNotEmpty = "INSTALLATION_NOT_EMPTY";
    /// <summary>401: login yoki parol noto'g'ri (ikkalasi bir xil javob).</summary>
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
}

/// <summary>Xato tanasi (RFC 7807 + <c>code</c>). <paramref name="Current"/> — 409 ROW_CONFLICT da joriy yozuv (JSON).</summary>
public sealed record ProblemDto(int Status, string Title, string Code, string? Detail = null, JsonElement? Current = null);

/// <summary>Rollar (TZ 5.6; docs/api-v2.md §2). Qorovul — faqat Davomat → Bugun.</summary>
public enum UserRole
{
    Admin = 1,
    Buxgalter = 2,
    Rahbar = 3,
    Qorovul = 4,
}

/// <summary>Xodim hisob usuli (TZ 4.3): kunbay (Kun qo'lda) yoki jadval bo'yicha (soatlar davomatdan).</summary>
public enum CalcMode
{
    Daily = 0,
    Schedule = 1,
}
