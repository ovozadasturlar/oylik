using System.Net;
using Oylik.Contracts;

namespace Oylik.Client.Connection;

/// <summary>
/// 6.1 «Manzilni o'zi topish»: shlyuzi bor adapterlarning xususiy /24 tarmog'idagi 254 manzilga parallel
/// <c>http://ip:port/api/health</c> (har biri <see cref="Api.DiscoveryProbeTimeout"/>) — <c>serverId</c> eslab qolingan ID bilan
/// mos birinchi javob. Doimiy fon skani yo'q: yo'nalishdan kelib chiqqan qidiruv <see cref="Api.DiscoveryMinInterval"/> da
/// ko'pi bilan bir marta (<see cref="FindAsync"/> force=false); Sozlamalardagi [Tekshirish] — force=true.
/// Prober va adapterlar inject qilinadi (testlar).
/// </summary>
public sealed class ServerDiscovery
{
    /// <summary>Bitta manzilni so'rash: health javobi yoki null (javob yo'q / xato). Muddatni prober o'zi chegaralamasa ham bo'ladi.</summary>
    public delegate Task<HealthResponse?> Prober(string baseUrl, CancellationToken ct);

    private static readonly HttpClient ProbeHttp = new(new SocketsHttpHandler { ConnectTimeout = Api.DiscoveryProbeTimeout })
    {
        Timeout = Api.DiscoveryProbeTimeout + TimeSpan.FromSeconds(1),
    };

    private readonly TimeProvider _clock;
    private readonly Func<IEnumerable<NetInterface>> _interfaces;
    private readonly Prober _probe;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset? _lastAutoRun;

    public ServerDiscovery(TimeProvider? clock = null, Func<IEnumerable<NetInterface>>? interfaces = null, Prober? probe = null)
    {
        _clock = clock ?? TimeProvider.System;
        _interfaces = interfaces ?? LanAddress.Current;
        _probe = probe ?? DefaultProbeAsync;
    }

    /// <summary>Qidiruv porti: oxirgi health'dagi lanPort → lokal manzil porti → 5000.</summary>
    public static int PortFor(int? lanPort, string? localUrl) =>
        lanPort is > 0 and <= 65535 ? lanPort.Value
        : localUrl is not null && Uri.TryCreate(ServerClient.NormalizeUrl(localUrl), UriKind.Absolute, out var u) && !u.IsDefaultPort ? u.Port
        : 5000;

    /// <summary>Lokal manzil IP literal (IPv4) — qidiruv uni almashtira oladi; domen/kompyuter nomi — hech qachon.</summary>
    public static bool IsReplaceable(string? localUrl) =>
        localUrl is null
        || (Uri.TryCreate(ServerClient.NormalizeUrl(localUrl), UriKind.Absolute, out var u) && u.HostNameType == UriHostNameType.IPv4);

    /// <summary>
    /// <paramref name="serverId"/> li serverni LAN'dan qidiradi. force=false — oxirgi avtomatik qidiruvdan
    /// <see cref="Api.DiscoveryMinInterval"/> o'tmagan bo'lsa darhol null (skan qilinmaydi).
    /// </summary>
    public async Task<string?> FindAsync(Guid serverId, int port, bool force = false, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
            return null; // boshqa qidiruv ketmoqda
        try
        {
            var now = _clock.GetUtcNow();
            if (!force)
            {
                if (_lastAutoRun is { } last && now - last < Api.DiscoveryMinInterval)
                    return null;
                _lastAutoRun = now;
            }

            var candidates = LanAddress.DiscoverySubnets(_interfaces())
                .SelectMany(net =>
                {
                    var b = net.GetAddressBytes();
                    return Enumerable.Range(1, 254).Select(i => $"http://{b[0]}.{b[1]}.{b[2]}.{i}:{port}");
                })
                .ToList();
            if (candidates.Count == 0)
                return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = candidates.Select(url => ProbeOneAsync(url, serverId, cts.Token)).ToList();
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending);
                pending.Remove(done);
                if (await done is { } found)
                {
                    await cts.CancelAsync(); // qolganlarini to'xtatamiz
                    return found;
                }
            }
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> ProbeOneAsync(string url, Guid serverId, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Api.DiscoveryProbeTimeout + TimeSpan.FromSeconds(1));
            var health = await _probe(url, cts.Token);
            return health?.ServerId == serverId ? url : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException
                                       or ServerException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<HealthResponse?> DefaultProbeAsync(string baseUrl, CancellationToken ct) =>
        await new ServerClient(baseUrl, null, ProbeHttp).HealthAsync(ct);
}
