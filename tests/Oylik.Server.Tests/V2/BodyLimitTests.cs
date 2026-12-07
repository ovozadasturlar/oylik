using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Xunit;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (1f): tana autentifikatsiyadan oldin o'qilmaydi — anonim import-legacy (512 MB gacha ruxsat) 401 oladi, server tanani tortmaydi;
/// anonim yo'llarda tana limiti kichik (64 KB → 413). Admin importi katta tana bilan ishlaydi.
/// </summary>
public sealed class BodyLimitTests : IDisposable
{
    private readonly TestServer _server;
    private readonly ServerReads _reads = new();

    public BodyLimitTests() =>
        _server = new TestServer { ExtraServices = s => s.AddSingleton<IStartupFilter>(new CountServerReads(_reads)) };

    public void Dispose() => _server.Dispose();

    /// <summary>Server pipeline'i tanadan necha bayt o'qiganini sanaydi (pipeline boshida — har qanday o'qish shu orqali).</summary>
    private sealed class ServerReads
    {
        public long Bytes;
        public System.Collections.Concurrent.ConcurrentBag<long?> ContentLengths { get; } = [];
    }

    private sealed class CountServerReads(ServerReads reads) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                reads.ContentLengths.Add(http.Request.ContentLength);
                http.Request.Body = new CountingStream(http.Request.Body, reads);
                return nextMiddleware(http);
            });
            next(app);
        };
    }

    private sealed class CountingStream(Stream inner, ServerReads reads) : Stream
    {
        private int Add(int n)
        {
            Interlocked.Add(ref reads.Bytes, n);
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Add(inner.Read(buffer, offset, count));
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Add(await inner.ReadAsync(buffer.AsMemory(offset, count), ct));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Add(await inner.ReadAsync(buffer, ct));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Uzun JSON (<c>{"schemaVersion":1,"sourcePath":"aaaa…"}</c>) — dangasa yasaladi (xotirada to'liq turmaydi).</summary>
    private sealed class CountingJsonStream(long size) : Stream
    {
        private static readonly byte[] Head = Encoding.ASCII.GetBytes("{\"schemaVersion\":1,\"sourcePath\":\"");
        private static readonly byte[] Tail = Encoding.ASCII.GetBytes("\",\"tables\":{}}");
        private long _position;

        public long BytesRead => _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => size;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, size - _position);
            for (var i = 0; i < n; i++)
            {
                var p = _position + i;
                buffer[offset + i] = p < Head.Length ? Head[p]
                    : p >= size - Tail.Length ? Tail[p - (size - Tail.Length)]
                    : (byte)'a';
            }
            _position += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpRequestMessage Post(string route, CountingJsonStream body, bool chunked = false)
    {
        var content = new StreamContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
        content.Headers.ContentLength = chunked ? null : body.Length;
        var req = new HttpRequestMessage(HttpMethod.Post, route) { Content = content };
        req.Headers.TransferEncodingChunked = chunked;
        return req;
    }

    [Fact]
    public async Task Anonymous_import_legacy_is_401_without_the_server_reading_the_body()
    {
        var body = new CountingJsonStream(64L * 1024 * 1024);

        var res = await _server.CreateClient().SendAsync(Post(ApiV2.Routes.ImportLegacy, body));

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _reads.Bytes.Should().Be(0, "64 MB tana autentifikatsiyasiz o'qilmaydi/tahlil qilinmaydi");
    }

    [Fact]
    public async Task Admin_import_legacy_reads_a_body_larger_than_the_default_limit()
    {
        var (desktop, _, _, _) = await _server.RegisterV2Async();
        var admin = await _server.AdminAsync(desktop);
        var body = new CountingJsonStream(BodyLimits.Default + 1024 * 1024); // B4 (1f-2): sukut 2 MB — import-legacy limitni o'zi oshiradi
        _reads.Bytes = 0; // ro'yxat/login so'rovlari sanalmasin

        var res = await admin.SendAsync(Post(ApiV2.Routes.ImportLegacy, body));

        _reads.Bytes.Should().Be(body.Length, "Admin tasdiqlangach tana to'liq o'qiladi");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, "jadvallar yo'q — tahlil qilinib, mazmun tekshiruvida rad");
    }

    [Theory]
    [InlineData("installations", false)]
    [InlineData("pair", false)]
    [InlineData("join", false)]
    [InlineData("login", false)]
    [InlineData("bootstrap", false)]
    [InlineData("installations", true)]
    [InlineData("login", true)]
    public async Task Anonymous_routes_reject_bodies_above_64_kb(string name, bool chunked)
    {
        var route = name switch
        {
            "installations" => Api.Routes.Installations,
            "pair" => Api.Routes.PairDevice,
            "join" => Api.Routes.JoinInstallation,
            "login" => ApiV2.Routes.Login,
            _ => ApiV2.Routes.AdminBootstrap,
        };
        var body = new CountingJsonStream(Endpoints.AnonymousMaxBodyBytes + 1024);

        var res = await _server.CreateClient().SendAsync(Post(route, body, chunked));

        _reads.ContentLengths.Should().ContainSingle().Which.Should().Be(chunked ? null : body.Length, "uzunlik sarlavhasi (chunked — yo'q)");
        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, name);
        _reads.Bytes.Should().BeLessThanOrEqualTo(chunked ? Endpoints.AnonymousMaxBodyBytes + 64 * 1024 : 0,
            "uzunlik ma'lum — umuman o'qilmaydi; chunked — limitdan oshgan zahoti to'xtaydi");
    }

    [Fact]
    public async Task Small_anonymous_requests_still_work()
    {
        var (_, id, apiKey, password) = await _server.RegisterV2Async(); // POST /api/installations
        (await _server.LoginV2Async(apiKey, "admin", password)).Login.User.Login.Should().Be("admin");
        id.Should().NotBe(Guid.Empty);
    }
}
