using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;

namespace Oylik.Server;

/// <summary>
/// B4 (1f-2): so'rov tanasi limitlari (bayt) — haqiqiy eng katta yuk o'lchamidan (<c>RouteBodyLimitsTests</c> o'lchaydi va tekshiradi).
/// JSON <c>Api.Json</c> bilan: kirill harfi <c>\uXXXX</c> — 6 bayt.
/// </summary>
public static class BodyLimits
{
    private const long Kb = 1024, Mb = 1024 * Kb;

    /// <summary>Kestrel global limiti va o'z limiti berilmagan yo'llar (oddiy CRUD — bir necha KB).</summary>
    public const long Default = 2 * Mb;

    /// <summary>v1 voqealar (telefon, <c>Api.MaxEventsPageSize</c> = 500 ≈ 100 KB) va v2 tanishlar (agent, 500 ≈ 90 KB; eng uzun maydonlar bilan 135 KB): ≥ 4 × to'liq paket — telefon 413 olmaydi.</summary>
    public const long Batch = 512 * Kb;

    /// <summary>Yuz: 1 MB JPEG base64 JSON'da ≈ 1,4 MB (v1 yuz, terminal buyrug'i UploadFace, buyruq natijasi); v2 xom JPEG ≤ 1 MB.</summary>
    public const long Face = 2 * Mb;

    /// <summary>v1 PUT employees (agent terminaldan tiklash, izohsiz): 3000 xodim × ism 100 harf (kirill) ≈ 2,3 MB.</summary>
    public const long Employees = 4 * Mb;

    /// <summary>v1 terminal holati: <c>FacedTabels</c> ≤ 100 000 ≈ 0,9 MB.</summary>
    public const long TerminalStatus = 2 * Mb;

    /// <summary>v2 import: 2000 qator × ism, tarmoq, izoh 100 harf (kirill) ≈ 3,9 MB (desktop fayli — faqat ism va pul, ≈ 1,5 MB).</summary>
    public const long Import = 8 * Mb;

    /// <summary>v2 terminallar ro'yxati / holati (≤ <c>ApiV2.MaxTerminals</c>, xato matni 500 belgigacha saqlanadi) ≈ 7 KB.</summary>
    public const long Terminals = 256 * Kb;

    public static RouteHandlerBuilder WithBodyLimit(this RouteHandlerBuilder builder, long bytes) =>
        builder.WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(bytes));

    /// <summary>
    /// Tanani handler o'zi, ruxsatdan KEYIN o'qiydi va limitni o'zi oshiradi (import-legacy, 512 MB). Oldindan katta limit metama'lumot
    /// sifatida berilmaydi — anonimga ham yoqilib qolardi; bu belgisiz esa <see cref="Default"/> qo'llanardi.
    /// </summary>
    public static RouteHandlerBuilder WithHandlerBodyLimit(this RouteHandlerBuilder builder) => builder.WithMetadata(HandlerBodyLimit.Instance);

    public sealed class HandlerBodyLimit
    {
        public static readonly HandlerBodyLimit Instance = new();
    }
}

/// <summary>
/// B4 (1f): yo'lning tana limiti (<see cref="IRequestSizeLimitMetadata"/>; berilmagan bo'lsa <see cref="BodyLimits.Default"/>) — tana
/// o'qilishidan OLDIN: Content-Length katta bo'lsa darhol 413 (bayt o'qilmaydi); uzunligi noma'lum (chunked) tana limitdan oshgan zahoti 413.
/// Kestrel'ning o'z limiti ham shu qiymatga qo'yiladi; bu qatlam esa xatti-harakatni xostdan qat'i nazar bir xil qiladi (TestServer
/// limitni qo'llamaydi).
/// </summary>
public sealed class RequestBodyLimit(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext http)
    {
        var metadata = http.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<BodyLimits.HandlerBodyLimit>() is not null || http.WebSockets.IsWebSocketRequest)
            return next(http);
        var routeLimit = metadata?.GetMetadata<IRequestSizeLimitMetadata>();
        if ((routeLimit is null ? BodyLimits.Default : routeLimit.MaxRequestBodySize) is not { } limit)
            return next(http);
        if (http.Request.ContentLength > limit)
        {
            http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return Task.CompletedTask;
        }
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = limit;
        http.Request.Body = new LimitedStream(http.Request.Body, limit);
        return next(http);
    }

    /// <summary>Faqat o'qish; <paramref name="limit"/> dan ortiq bayt kelsa <see cref="BadHttpRequestException"/> (413).</summary>
    public sealed class LimitedStream(Stream inner, long limit) : Stream
    {
        private long _read;

        private int Count(int n)
        {
            _read += n;
            if (_read > limit)
                throw new BadHttpRequestException("So'rov tanasi juda katta.", StatusCodes.Status413PayloadTooLarge);
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Count(await inner.ReadAsync(buffer.AsMemory(offset, count), ct));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Count(await inner.ReadAsync(buffer, ct));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
