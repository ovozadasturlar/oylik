using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Xunit;
using Xunit.Abstractions;
using PayrollEndpoints = Oylik.Server.V2.PayrollEndpoints;
using TerminalV2Endpoints = Oylik.Server.V2.TerminalV2Endpoints;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (1f-2): global limit 2 MB (Kestrel va limit berilmagan yo'llar); katta yo'llar — o'z limiti, eng katta haqiqiy yuk o'lchamidan.
/// Telefon voqealari (v1): limit ≥ 4 × to'liq paket (<see cref="Api.MaxEventsPageSize"/>) — telefon 413 olmaydi.
/// </summary>
public sealed class RouteBodyLimitsTests(ITestOutputHelper output) : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 14, 10, 30, 0, TimeSpan.FromHours(5));
    private readonly TestServer _server = new();

    public void Dispose() => _server.Dispose();

    private static long Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Api.Json).LongLength;

    /// <summary>Kirill harflari — JSON'da <c>\uXXXX</c> (6 bayt), eng og'ir holat.</summary>
    private static string Cyrillic(int length) => new('Ж', length);

    private static string Base64Jpeg() => Convert.ToBase64String(new byte[TerminalEndpoints.MaxBlobBytes]);

    private static string Tabel(int i) => (90_000_000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Yo'lning amaldagi limiti (metama'lumot, yo'q bo'lsa — sukut); null — tanani handler o'zi, ruxsatdan keyin cheklaydi.</summary>
    private Dictionary<(string Method, string Route), long?> RouteLimits()
    {
        var endpoints = _server.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        var limits = new Dictionary<(string, string), long?>();
        foreach (var endpoint in endpoints)
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                if (method is "POST" or "PUT" or "PATCH")
                    limits.Add((method, endpoint.RoutePattern.RawText!),
                        endpoint.Metadata.GetMetadata<BodyLimits.HandlerBodyLimit>() is not null ? null
                        : endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>() is { } m ? m.MaxRequestBodySize
                        : BodyLimits.Default);
        return limits;
    }

    [Fact]
    public void Each_route_limit_fits_its_largest_real_payload_and_nothing_else_exceeds_2_mb()
    {
        _server.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MaxRequestBodySize
            .Should().Be(BodyLimits.Default, "Kestrel'ning 30 MB sukuti o'rniga");
        var limits = RouteLimits();

        var events = Enumerable.Range(0, Api.MaxEventsPageSize)
            .Select(_ => new AttendanceEventDto(Guid.NewGuid(), Guid.NewGuid(), AttendanceType.Out, Now, Guid.NewGuid())).ToList();
        var serial = new string('S', TerminalV2Endpoints.MaxSerialLength);
        var taps = Enumerable.Range(0, Api.MaxEventsPageSize) // terminal seriyasi ~20 belgi, tabel ≤ 8 raqam
            .Select(i => new TapDto("DS-K1T343MX012345678", 1_000_000 + i, Now, Tabel(i), "checkOut", true)).ToList();
        var longestTaps = Enumerable.Range(0, Api.MaxEventsPageSize) // server qabul qiladigan eng uzun maydonlar
            .Select(i => new TapDto(serial, long.MaxValue - i, Now, new string('9', 32), new string('b', 32), true)).ToList();
        var employees = Enumerable.Range(0, 3000) // agent terminaldan tiklaydi (izohsiz); ism — server chegarasigacha
            .Select(i => new EmployeeDto(Guid.NewGuid(), Cyrillic(Endpoints.MaxNameLength), null, true, Now, 24 * 60, Tabel(i))).ToList();
        var import = new ImportRequest(2026, 10, Enumerable.Range(0, PayrollEndpoints.MaxImportRows)
            .Select(i => new ImportRowDto(Cyrillic(100), ApiV2.MaxMoney, ApiV2.MaxMoney, 30.5m, ApiV2.MaxMoney, Tabel(i), Cyrillic(100), Cyrillic(100))).ToList());
        var face = new EmployeeFaceDto(Guid.NewGuid(), Base64Jpeg(), Now);
        var upload = new CreateTerminalCommandRequest(TerminalCommandType.UploadFace, Guid.NewGuid(), Base64Jpeg(), Guid.NewGuid());
        var result = new TerminalCommandResultRequest(new string('x', 2000), Base64Jpeg());
        var status = new TerminalStatusDto(true, serial, "192.0.2.10", new string('m', 200), new string('x', 2000), Now, 100_000,
            Enumerable.Range(0, 100_000).Select(i => 90_000_000 + i).ToList(), Cyrillic(200), "1.0.0");
        var statusV2 = Enumerable.Range(0, ApiV2.MaxTerminals)
            .Select(_ => new TerminalStatusV2Dto(serial, true, Now, Cyrillic(2000), 3000, 3000, 12, Guid.NewGuid())).ToList();
        var terminals = Enumerable.Range(0, ApiV2.MaxTerminals)
            .Select(i => new TerminalConfigDto(serial, Cyrillic(ApiV2.MaxTerminalNameLength), TerminalMode.Auto, true, Cyrillic(100), Cyrillic(100), Cyrillic(100))).ToList();

        var guid = "/{id:guid}";
        foreach (var (method, route, payload, margin) in new (string, string, long, int)[]
                 {
                     ("POST", Api.Routes.Events, Size(events), 4), // telefon paketi × 4
                     ("POST", ApiV2.Routes.TerminalTaps, Size(taps), 4), // agent paketi × 4
                     ("POST", ApiV2.Routes.TerminalTaps, Size(longestTaps), 2),
                     ("PUT", Api.Routes.Employees, Size(employees), 1),
                     ("POST", ApiV2.Routes.Import, Size(import), 1),
                     ("PUT", "/api/employees" + guid + "/face", Size(face), 1),
                     ("PUT", ApiV2.Routes.Employees + guid + "/face", TerminalEndpoints.MaxBlobBytes, 1), // xom JPEG
                     ("POST", Api.Routes.TerminalCommands, Size(upload), 1),
                     ("POST", ApiV2.Routes.TerminalCommands, Size(upload), 1),
                     ("POST", "/api/terminal/commands" + guid + "/result", Size(result), 1),
                     ("POST", ApiV2.Routes.TerminalCommands + guid + "/result", Size(result), 1),
                     ("PUT", Api.Routes.TerminalStatus, Size(status), 1),
                     ("POST", ApiV2.Routes.TerminalStatus, Size(statusV2), 1),
                     ("PUT", ApiV2.Routes.Terminals, Size(terminals), 1),
                 })
        {
            output.WriteLine($"{method} {route,-45} yuk {payload,12:N0} B × {margin} ≤ limit {limits[(method, route)],12:N0} B");
            limits[(method, route)].Should().BeGreaterThanOrEqualTo(payload * margin, $"{method} {route}");
        }

        limits[("POST", ApiV2.Routes.ImportLegacy)].Should().BeNull("import-legacy limitni Admin tasdiqlangach o'zi oshiradi");
        limits.Where(l => l.Value is null).Should().ContainSingle();
        limits.Where(l => l.Value > BodyLimits.Default).Select(l => l.Key).Should().BeEquivalentTo(
            [("PUT", Api.Routes.Employees), ("POST", ApiV2.Routes.Import)], "boshqa yo'llar 2 MB dan oshmaydi");
    }

    [Fact]
    public async Task Phone_full_event_batch_is_accepted()
    {
        var (desktop, id, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        var employee = (await (await admin.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov Xodim"), Api.Json))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<EmployeeV2Dto>(Api.Json))!;
        var (phone, deviceId) = await _server.PairAsync(desktop, id);
        var events = Enumerable.Range(0, Api.MaxEventsPageSize)
            .Select(i => new AttendanceEventDto(Guid.NewGuid(), employee.Id, i % 2 == 0 ? AttendanceType.In : AttendanceType.Out,
                Now.AddDays(-30).AddMinutes(i * 61), deviceId)).ToList();

        var res = await phone.PostAsJsonAsync(Api.Routes.Events, events, Api.Json);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadFromJsonAsync<PostEventsResponse>(Api.Json))!.Accepted.Should().HaveCount(Api.MaxEventsPageSize);
    }

    /// <summary>Haqiqiy JSON obyekt + to'ldiruvchi (<c>"pad"</c> — DTO'da yo'q, e'tiborsiz) — aniq <paramref name="size"/> bayt.</summary>
    private static ByteArrayContent Padded(string json, long size)
    {
        var head = Encoding.UTF8.GetBytes(json.TrimEnd('}') + ",\"pad\":\"");
        var body = new byte[size];
        head.CopyTo(body, 0);
        body.AsSpan(head.Length, (int)size - head.Length - 2).Fill((byte)'a');
        body[^2] = (byte)'"';
        body[^1] = (byte)'}';
        return new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
    }

    [Fact]
    public async Task Default_limit_applies_to_ordinary_routes_and_big_routes_have_their_own()
    {
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        const long mb = 1024 * 1024;

        // Oddiy yo'l — sukut 2 MB
        (await admin.PostAsync(ApiV2.Routes.Employees, Padded("""{"fullName":"Sinov Xodim"}""", BodyLimits.Default)))
            .StatusCode.Should().Be(HttpStatusCode.OK, "limit ichida");
        (await admin.PostAsync(ApiV2.Routes.Employees, Padded("""{"fullName":"Test A"}""", BodyLimits.Default + 1)))
            .StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await admin.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Should().ContainSingle();

        // Import — o'z limiti (2 MB dan katta): tana o'qilib, mazmun tekshiruvida rad etiladi (qator yo'q)
        var import = await admin.PostAsync(ApiV2.Routes.Import, Padded("""{"year":2026,"month":10,"rows":[]}""", 3 * mb));
        import.StatusCode.Should().Be(HttpStatusCode.BadRequest, await import.Content.ReadAsStringAsync());
        (await admin.PostAsync(ApiV2.Routes.Import, Padded("""{"year":2026,"month":10,"rows":[]}""", BodyLimits.Import + 1)))
            .StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);

        // v2 yuz (xom JPEG): 1 MB dan katta — o'z xabari bilan 400; yuz limitidan katta — 413
        var employee = (await admin.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Single();
        HttpContent Jpeg(long size)
        {
            var bytes = new byte[size];
            (bytes[0], bytes[1], bytes[2], bytes[3]) = ((byte)0xFF, (byte)0xD8, (byte)0xFF, (byte)0xE0);
            return new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("image/jpeg") } };
        }
        var faceRoute = ApiV2.Routes.Employee(employee.Id) + "/face";
        var tooBig = await admin.PutAsync(faceRoute, Jpeg(TerminalEndpoints.MaxBlobBytes + mb / 2));
        tooBig.StatusCode.Should().Be(HttpStatusCode.BadRequest, await tooBig.Content.ReadAsStringAsync());
        (await tooBig.Content.ReadAsStringAsync()).Should().Contain("1 MB");
        (await admin.PutAsync(faceRoute, Jpeg(BodyLimits.Face + 1))).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }
}
