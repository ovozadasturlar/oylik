using System.Text.Json;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Client.Connection;

/// <summary>Kiritilgan server manzillari tekshiruvi natijasi (matni — klient UI'da).</summary>
public enum AddressProblem
{
    None,
    /// <summary>Ikkala maydon ham bo'sh.</summary>
    Required,
    /// <summary>URL formati noto'g'ri.</summary>
    Invalid,
    /// <summary>Hech bir manzil javob bermadi (<see cref="AddressCheckResult.Error"/> — oxirgi xato).</summary>
    Unreachable,
    /// <summary>Lokal va global — boshqa-boshqa server.</summary>
    Differ,
    /// <summary>Server v2 protokolini bilmaydi.</summary>
    OldProtocol,
    /// <summary>Manzil kutilgan serverniki emas (<see cref="AddressCheckResult.ForeignUrl"/>): kalit boshqa serverniki.</summary>
    OtherServer,
}

/// <param name="Local">Normallashtirilgan lokal manzil (bo'sh — null).</param>
/// <param name="LocalAlive">Lokal javob berdimi (manzil berilmagan — null).</param>
public sealed record AddressCheckResult(
    AddressProblem Problem,
    string? Local = null,
    string? Global = null,
    Guid? ServerId = null,
    bool? LocalAlive = null,
    bool? GlobalAlive = null,
    string? Error = null,
    string? ForeignUrl = null)
{
    public bool Ok => Problem == AddressProblem.None;
}

/// <summary>
/// 6.1 / B4 (3d): kiritilgan manzillar — format, javob (ikkalasiga bir vaqtda health), bitta server, v2 protokoli; kutilgan server
/// ID berilsa — tirik manzil(lar) shu serverniki. Bittasi tirik bo'lishi yetarli (masalan, domen LAN ichidan ochilmasa).
/// O'rnatish, «Server yo'q» va Sozlamalar uchun umumiy.
/// </summary>
public static class AddressCheck
{
    public static async Task<AddressCheckResult> VerifyAsync(string? localText, string? globalText, Guid? expectedServerId = null,
        Func<string, HttpClient?>? http = null, CancellationToken ct = default)
    {
        static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var local = Clean(localText);
        var global = Clean(globalText);
        if (local is null && global is null)
            return new(AddressProblem.Required);
        if ((local is not null && !ServerClient.IsValidUrl(local)) || (global is not null && !ServerClient.IsValidUrl(global)))
            return new(AddressProblem.Invalid);
        local = local is null ? null : ServerClient.NormalizeUrl(local);
        global = global is null ? null : ServerClient.NormalizeUrl(global);

        string? lastError = null;
        async Task<HealthResponse?> Probe(string? url)
        {
            if (url is null)
                return null;
            try
            {
                return await ServerConnection.ProbeAsync(url, http, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or ServerException or JsonException
                                           || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                lastError = ex.Message;
                return null;
            }
        }
        var localProbe = Probe(local);
        var globalProbe = Probe(global);
        var (localHealth, globalHealth) = (await localProbe, await globalProbe);
        AddressCheckResult Result(AddressProblem problem, Guid? id = null, string? foreign = null) =>
            new(problem, local, global, id, local is null ? null : localHealth is not null, global is null ? null : globalHealth is not null,
                lastError, foreign);

        if (expectedServerId is { } expected)
        {
            if (localHealth is not null && localHealth.ServerId != expected)
                return Result(AddressProblem.OtherServer, foreign: local);
            if (globalHealth is not null && globalHealth.ServerId != expected)
                return Result(AddressProblem.OtherServer, foreign: global);
        }
        if (localHealth is not null && globalHealth is not null && localHealth.ServerId != globalHealth.ServerId)
            return Result(AddressProblem.Differ);
        if ((localHealth ?? globalHealth) is not { } health)
            return Result(AddressProblem.Unreachable);
        if (health.Protocol != ApiV2.Protocol)
            return Result(AddressProblem.OldProtocol);
        return Result(AddressProblem.None, health.ServerId);
    }
}
