namespace Oylik.Contracts.V2;

// ---------- Kirish, hisoblar, sessiyalar (docs/api-v2.md §2) ----------

public sealed record LoginRequest(string Login, string Password, string? DeviceName = null);

/// <summary>
/// <paramref name="TimeZoneId"/> — o'rnatma vaqt zonasi (IANA, masalan «Asia/Tashkent»): desktop hamma sana/vaqtni SHU zonada ko'rsatadi va
/// kiritadi (kompyuter zonasi emas). null — eski server (+05:00 deb olinadi).
/// </summary>
public sealed record LoginResponse(string Token, DateTimeOffset ExpiresAt, UserDto User, string? TimeZoneId = null);

public sealed record UserDto(Guid Id, string Login, string Name, UserRole Role, bool IsActive, DateTimeOffset CreatedAt, string RowVersion);

public sealed record CreateUserRequest(string Login, string Name, UserRole Role, string Password);

/// <summary>PATCH: faqat berilgan maydonlar o'zgaradi; <paramref name="RowVersion"/> majburiy (409 ROW_CONFLICT).</summary>
public sealed record UpdateUserRequest(string? Name = null, UserRole? Role = null, bool? IsActive = null, string RowVersion = "");

public sealed record SetPasswordRequest(string NewPassword, string? CurrentPassword = null);

public sealed record SessionDto(Guid Id, Guid UserId, string UserLogin, string? DeviceName, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? LastSeenAt);
