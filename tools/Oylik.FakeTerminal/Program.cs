// Soxta Hikvision terminali (0.3.5, haqiqiy ikki jarayonli agent mashqi uchun): faqat 127.0.0.1:<port> da ISAPI,
// har so'rov tests/Oylik.Server.Tests/FakeHikTerminal.cs ga (HttpMessageHandler) uzatiladi.
// Ishga tushirish:
//   dotnet run --project tools/Oylik.FakeTerminal -- --port 8081 --users 5 --faces --events 7 --night
// Agentda «Terminal qo'shish»: manzil 127.0.0.1:8081, login/parol — istalgan (parol bo'sh bo'lmasin; tekshirilmaydi, digest so'ralmaydi).
// Argumentlar: --port P (8081) · --serial S (SINOV-0001) · --users N (5; sintetik «Sinov Xodim N», tabel 101, 102, …)
//   · --faces (hammasida yuz bor) · --events N (oxirgi N kun va bugun hozirgacha: ~08:xx keldi, ~18:xx ketdi; 0 — voqea yo'q)
//   · --night (qo'shimcha «Sinov Tungi Xodim», tabel 900: ~20:xx keldi, ertasi ~08:xx ketdi; birinchi kun — ertalabki «ketdi»,
//     teskari juft holati) · --skew M (terminal soati M daqiqa farqli; agent soatni qo'ysa — o'sha saqlanadi) · --seed S (1).
// Rejim avtomatik (voqeada attendanceStatus yo'q). Konsolga har so'rov bir qator: usul, yo'l, javob kodi — sarlavha va tana chiqmaydi.
using System.Globalization;
using System.Net;
using Oylik.Server.Tests;

int port = 8081, users = 5, days = 0, seed = 1;
double skewMinutes = 0;
var serial = "SINOV-0001";
bool faces = false, night = false;
try
{
    for (var i = 0; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new FormatException($"{args[i]} qiymatsiz");
        switch (args[i])
        {
            case "--port": port = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--serial": serial = Next(); break;
            case "--users": users = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--faces": faces = true; break;
            case "--events": days = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--night": night = true; break;
            case "--skew": skewMinutes = double.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--seed": seed = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            default: throw new FormatException($"noma'lum argument {args[i]}");
        }
    }
    if (port is < 1 or > 65535 || users is < 0 or > 500 || days is < 0 or > 400 || string.IsNullOrWhiteSpace(serial))
        throw new FormatException("--port 1–65535, --users 0–500, --events 0–400, --serial bo'sh emas");
}
catch (FormatException ex)
{
    Console.Error.WriteLine($"Xato: {ex.Message}. Namuna: --port 8081 --users 5 --faces --events 7 --night");
    return 2;
}

var terminal = new FakeHikTerminal { SerialNo = serial, FilterByTime = true };
var dayStaff = Enumerable.Range(1, users).Select(n => ((100 + n).ToString(CultureInfo.InvariantCulture), $"Sinov Xodim {n}")).ToList();
const string NightNo = "900";
foreach (var (no, name) in dayStaff)
    terminal.Users[no] = (name, true);
if (night)
    terminal.Users[NightNo] = ("Sinov Tungi Xodim", true);
if (faces)
    terminal.Faces.UnionWith(terminal.Users.Keys);

var rnd = new Random(seed);
var now = DateTimeOffset.Now;
var firstDay = now.Date.AddDays(-days);
var windowStart = new DateTimeOffset(firstDay, TimeZoneInfo.Local.GetUtcOffset(firstDay)); // oyna boshi — yarim tun
var taps = new List<(string No, DateTimeOffset Time)>();
if (days > 0)
{
    for (var day = firstDay.AddDays(-1); day <= now.Date; day = day.AddDays(1))
    {
        if (day >= firstDay)
            foreach (var (no, _) in dayStaff)
                taps.AddRange([(no, At(day, 8)), (no, At(day, 18))]);
        if (night)
            taps.AddRange([(NightNo, At(day, 20)), (NightNo, At(day.AddDays(1), 8))]);
    }
}
long serialNo = 0;
foreach (var (no, time) in taps.Where(t => t.Time >= windowStart && t.Time <= now).OrderBy(t => t.Time))
    terminal.Events.Add((++serialNo, no, time));

var skew = TimeSpan.FromMinutes(skewMinutes);
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
var app = builder.Build();
using var invoker = new HttpMessageInvoker(terminal, disposeHandler: false);
var gate = new SemaphoreSlim(1, 1); // FakeHikTerminal ichidagi ro'yxatlar qulfsiz — so'rovlar navbat bilan
app.Run(async ctx =>
{
    var req = ctx.Request;
    using var body = new MemoryStream();
    await req.Body.CopyToAsync(body, ctx.RequestAborted);
    using var msg = new HttpRequestMessage(new HttpMethod(req.Method), $"http://127.0.0.1:{port}{req.Path}{req.QueryString}");
    if (body.Length > 0 || req.ContentType is not null)
    {
        msg.Content = new ByteArrayContent(body.ToArray());
        if (req.ContentType is not null)
            msg.Content.Headers.TryAddWithoutValidation("Content-Type", req.ContentType); // multipart (yuz yuklash) shunga qaraydi
    }
    await gate.WaitAsync(ctx.RequestAborted);
    try
    {
        var timeSets = terminal.TimeSets;
        terminal.LocalTime = (DateTimeOffset.Now + skew).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        using var resp = await invoker.SendAsync(msg, ctx.RequestAborted);
        if (terminal.TimeSets != timeSets) // agent soatni qo'ydi — keyingi javoblar shu vaqtdan yuradi
            skew = DateTimeOffset.Parse(terminal.LocalTime!, CultureInfo.InvariantCulture) - DateTimeOffset.Now;
        var bytes = await resp.Content.ReadAsByteArrayAsync(ctx.RequestAborted);
        ctx.Response.StatusCode = (int)resp.StatusCode;
        if (resp.Content.Headers.ContentType is { } type)
            ctx.Response.ContentType = type.ToString();
        await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {req.Method,-6} {req.Path} -> {(int)resp.StatusCode}");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        ctx.Response.StatusCode = 500;
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {req.Method,-6} {req.Path} -> 500 ({ex.GetType().Name})");
    }
    finally
    {
        gate.Release();
    }
});

Console.WriteLine($"Soxta terminal: http://127.0.0.1:{port} | seriya {serial} | xodim {users}{(night ? " + 1 tungi" : "")} | yuz: {(faces ? "bor" : "yo'q")}"
                  + $" | voqea {terminal.Events.Count} ({days} kun) | soat farqi {skewMinutes} daq. To'xtatish: Ctrl+C");
await app.RunAsync();
return 0;

DateTimeOffset At(DateTime day, int hour)
{
    var local = day.AddHours(hour).AddMinutes(rnd.Next(0, 30)).AddSeconds(rnd.Next(0, 60));
    return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
}
