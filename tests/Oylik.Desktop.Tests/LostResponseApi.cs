using Oylik.Client;
using Oylik.Client.Connection;
using Oylik.Contracts;

namespace Oylik.Desktop.Tests;

/// <summary>
/// B4 (3a): javobi yo'qolgan so'rov — POST serverga yetib bajariladi, lekin klient javob o'rniga <see cref="ServerUnavailableException"/>
/// oladi (tarmoq uzildi). Qolgan hammasi haqiqiy API'ga uzatiladi; yuborilgan POST tanalari <see cref="Posts"/> da.
/// </summary>
internal sealed class LostResponseApi(IOylikApi inner) : IOylikApi
{
    /// <summary>Shu yo'lga keyingi POST'ning javobi yo'qoladi (bir marta).</summary>
    public Func<string, bool>? LoseNext { get; set; }

    public List<(string Path, object? Body)> Posts { get; } = [];

    public UserSession? Session => inner.Session;
    public ApiState State => inner.State;

    public event Action? SessionExpired { add => inner.SessionExpired += value; remove => inner.SessionExpired -= value; }
    public event Action<ApiState>? StateChanged { add => inner.StateChanged += value; remove => inner.StateChanged -= value; }
    public event Action<SyncNudge>? Nudged { add => inner.Nudged += value; remove => inner.Nudged -= value; }
    public event Action<RealtimeState>? RealtimeChanged { add => inner.RealtimeChanged += value; remove => inner.RealtimeChanged -= value; }

    public async Task<T> PostAsync<T>(string path, object? body, CancellationToken ct = default)
    {
        Posts.Add((path, body));
        var result = await inner.PostAsync<T>(path, body, ct);
        if (LoseNext?.Invoke(path) == true)
        {
            LoseNext = null;
            throw new ServerUnavailableException("Javob yo'qoldi (test).");
        }
        return result;
    }

    public Task<HealthResponse> CheckAsync(CancellationToken ct = default) => inner.CheckAsync(ct);
    public Task<UserSession> LoginAsync(string login, string password, CancellationToken ct = default) => inner.LoginAsync(login, password, ct);
    public Task LogoutAsync(CancellationToken ct = default) => inner.LogoutAsync(ct);
    public Task<T> GetAsync<T>(string path, CancellationToken ct = default) => inner.GetAsync<T>(path, ct);
    public Task PostAsync(string path, object? body, CancellationToken ct = default) => inner.PostAsync(path, body, ct);
    public Task<T> PutAsync<T>(string path, object? body, CancellationToken ct = default) => inner.PutAsync<T>(path, body, ct);
    public Task<T> PatchAsync<T>(string path, object? body, CancellationToken ct = default) => inner.PatchAsync<T>(path, body, ct);
    public Task DeleteAsync(string path, CancellationToken ct = default) => inner.DeleteAsync(path, ct);
    public Task<byte[]?> GetBytesAsync(string path, CancellationToken ct = default) => inner.GetBytesAsync(path, ct);
    public Task PutBytesAsync(string path, byte[] content, string contentType, CancellationToken ct = default) =>
        inner.PutBytesAsync(path, content, contentType, ct);
}
