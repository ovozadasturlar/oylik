using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;

namespace Oylik.Server;

/// <summary>
/// B4 (1f): yo'lning tana limiti (<see cref="IRequestSizeLimitMetadata"/>) — tana o'qilishidan OLDIN: Content-Length katta bo'lsa
/// darhol 413 (bayt o'qilmaydi); uzunligi noma'lum (chunked) tana limitdan oshgan zahoti 413. Kestrel'ning o'z limiti ham shu qiymatga
/// qo'yiladi; bu qatlam esa xatti-harakatni xostdan qat'i nazar bir xil qiladi (TestServer limitni qo'llamaydi).
/// </summary>
public sealed class RequestBodyLimit(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext http)
    {
        if (http.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize is not { } limit)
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
