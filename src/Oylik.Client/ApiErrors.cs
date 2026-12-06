using System.Net;
using System.Text.Json;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Client;

/// <summary>Server javobi xato (ProblemDto): status, <see cref="ProblemCodes"/> kodi, sarlavha (server matni).</summary>
public class ApiException(HttpStatusCode status, string? code, string message, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode Status { get; } = status;
    public string? Code { get; } = code;

    /// <summary>ProblemDto.detail — masalan Core <c>DomainError</c> nomi (klient matnni o'z tilida beradi).</summary>
    public string? Detail => (InnerException as Connection.ServerException)?.Detail;
}

/// <summary>409 ROW_CONFLICT: yozuvni boshqa foydalanuvchi o'zgartirgan; <see cref="Current"/> — serverdagi joriy holat.</summary>
public sealed class ConflictException(string message, JsonElement? current, Exception? inner = null)
    : ApiException(HttpStatusCode.Conflict, ProblemCodes.RowConflict, message, inner)
{
    public JsonElement? Current { get; } = current;

    public T? CurrentAs<T>() => Current is { } c ? c.Deserialize<T>(Api.Json) : default;
}

/// <summary>PERIOD_CLOSED: oy yopiq — tahrir mumkin emas.</summary>
public sealed class PeriodClosedException(string message, Exception? inner = null)
    : ApiException(HttpStatusCode.Conflict, ProblemCodes.PeriodClosed, message, inner);

/// <summary>NO_PERMISSION (403): rol bu amalga ruxsat bermaydi.</summary>
public sealed class NoPermissionException(string message, Exception? inner = null)
    : ApiException(HttpStatusCode.Forbidden, ProblemCodes.NoPermission, message, inner);

/// <summary>401 INVALID_CREDENTIALS: login yoki parol noto'g'ri.</summary>
public sealed class InvalidCredentialsException(string message, Exception? inner = null)
    : ApiException(HttpStatusCode.Unauthorized, ProblemCodes.InvalidCredentials, message, inner);

/// <summary>401 SESSION_EXPIRED: sessiya tugagan / bekor qilingan / hisob o'chirilgan — qayta kirish kerak.</summary>
public sealed class SessionExpiredException(string message, Exception? inner = null)
    : ApiException(HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired, message, inner);

/// <summary>Protokol mos emas: <see cref="ServerProtocol"/> &lt; <see cref="ApiV2.Protocol"/> — server yangilansin; &gt; — dastur yangilansin.</summary>
public sealed class ProtocolMismatchException(int? serverProtocol)
    : ApiException(HttpStatusCode.UpgradeRequired, ProblemCodes.ProtocolMismatch, $"Protokol mos emas: server {serverProtocol?.ToString() ?? "1"}, dastur {ApiV2.Protocol}.")
{
    public int? ServerProtocol { get; } = serverProtocol;

    /// <summary>true — dastur eski (server yangiroq); false — server eski.</summary>
    public bool ClientIsOlder => ServerProtocol > ApiV2.Protocol;
}

/// <summary>Server javob bermadi (ulanish, DNS, vaqt tugashi, 502–504) — ekran «Server yo'q», o'zi qayta ulanadi.</summary>
public sealed class ServerUnavailableException(string message, Exception? inner = null)
    : ApiException(0, null, message, inner);
