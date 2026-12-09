using System.Net;
using System.Text;
using System.Text.Json;

namespace Oylik.Server.Tests;

/// <summary>Soxta Hikvision ISAPI (xotirada): deviceInfo, AcsEvent, foydalanuvchilar, yuz, davomat rejimi/tugmalari.</summary>
internal sealed class FakeHikTerminal : HttpMessageHandler
{
    public const string Serial = "AGENTSERIAL01";

    /// <summary>Shu terminalning seriya raqami (bir nechta terminal — har xil).</summary>
    public string SerialNo { get; init; } = Serial;

    public bool Online { get; set; } = true;

    /// <summary>/ISAPI/System/time javobidagi <c>localTime</c> matni (null — 404).</summary>
    public string? LocalTime { get; set; } = "2026-10-12T08:01:30+05:00";
    public int Requests { get; private set; }
    /// <summary>PUT /ISAPI/System/time soni (soat tuzatildi); yozilgan vaqt — <see cref="LocalTime"/>.</summary>
    public int TimeSets { get; private set; }
    public string? AttendanceMode { get; private set; }
    public int KeysWritten { get; private set; }
    public Dictionary<string, (string Name, bool Enabled)> Users { get; } = [];
    public HashSet<string> Faces { get; } = [];
    public List<(long Serial, string EmployeeNo, DateTimeOffset Time)> Events { get; } = [];
    /// <summary>0.3.5: haqiqiy terminal kabi faqat so'ralgan oraliqdagi voqealar (standart — hammasi, eski testlar uchun).</summary>
    public bool FilterByTime { get; set; }
    /// <summary>0.3.5: terminalga yozuvlar — foydalanuvchi yozildi (Record/Modify), o'chirildi; yuz yuklandi / o'chirildi (FDSearch/Delete).</summary>
    public List<string> UserWrites { get; } = [];
    public List<string> UserDeletes { get; } = [];
    public int FaceUploads { get; private set; }
    public int FaceDeletes { get; private set; }

    /// <summary>Yuzi bor foydalanuvchi rasmi (FDSearch → /LOCALS/pic) — har tabelga o'z JPEG baytlari.</summary>
    public static byte[] JpegOf(string employeeNo) => [0xFF, 0xD8, 0xFF, .. Encoding.ASCII.GetBytes(employeeNo)];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests++;
        if (!Online)
            throw new HttpRequestException("unreachable");
        var path = request.RequestUri!.AbsolutePath;
        var isMultipart = request.Content?.Headers.ContentType?.MediaType == "multipart/form-data";
        var body = request.Content is null || isMultipart ? "" : await request.Content.ReadAsStringAsync(ct);
        if (path.EndsWith("/ISAPI/System/time", StringComparison.Ordinal))
        {
            if (request.Method == HttpMethod.Put)
            {
                var start = body.IndexOf("<localTime>", StringComparison.Ordinal) + "<localTime>".Length;
                LocalTime = body[start..body.IndexOf("</localTime>", StringComparison.Ordinal)];
                TimeSets++;
                return Text("<ResponseStatus><statusCode>1</statusCode><statusString>OK</statusString></ResponseStatus>", "application/xml");
            }
            return LocalTime is null
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : Text($"<Time><timeMode>NTP</timeMode><localTime>{LocalTime}</localTime><timeZone>CST-5:00:00</timeZone></Time>", "application/xml");
        }
        if (path.EndsWith("/ISAPI/System/deviceInfo", StringComparison.Ordinal))
            return Text($"<DeviceInfo><model>DS-TEST</model><serialNumber>{SerialNo}</serialNumber><firmwareVersion>V1</firmwareVersion><deviceName>T</deviceName></DeviceInfo>", "application/xml");
        if (path.EndsWith("/ISAPI/AccessControl/AcsEvent", StringComparison.Ordinal))
        {
            DateTimeOffset from, to;
            using (var q = JsonDocument.Parse(body))
            {
                var cond = q.RootElement.GetProperty("AcsEventCond");
                from = DateTimeOffset.Parse(cond.GetProperty("startTime").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                to = DateTimeOffset.Parse(cond.GetProperty("endTime").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            }
            var list = Events.Where(e => !FilterByTime || (e.Time >= from && e.Time <= to)).Select(e => new { serialNo = e.Serial, employeeNoString = e.EmployeeNo, name = "X", time = e.Time.ToString("yyyy-MM-ddTHH:mm:sszzz") }).ToList();
            return Text(JsonSerializer.Serialize(new { AcsEvent = new { numOfMatches = list.Count, responseStatusStrg = "OK", InfoList = list } }), "application/json");
        }
        if (path.EndsWith("/ISAPI/AccessControl/UserInfo/Search", StringComparison.Ordinal))
        {
            using var q = JsonDocument.Parse(body);
            var cond = q.RootElement.GetProperty("UserInfoSearchCond");
            if (cond.TryGetProperty("EmployeeNoList", out var byNo))
            {
                var no = byNo[0].GetProperty("employeeNo").GetString()!;
                return Text(JsonSerializer.Serialize(new { UserInfoSearch = new { numOfMatches = Users.ContainsKey(no) ? 1 : 0 } }), "application/json");
            }
            var all = Users.Select(u => new { employeeNo = u.Key, name = u.Value.Name, Valid = new { enable = u.Value.Enabled }, numOfFace = Faces.Contains(u.Key) ? 1 : 0 }).ToList();
            return Text(JsonSerializer.Serialize(new { UserInfoSearch = new { numOfMatches = all.Count, responseStatusStrg = "OK", UserInfo = all } }), "application/json");
        }
        if (path.EndsWith("/ISAPI/AccessControl/UserInfo/Record", StringComparison.Ordinal) || path.EndsWith("/ISAPI/AccessControl/UserInfo/Modify", StringComparison.Ordinal))
        {
            using var q = JsonDocument.Parse(body);
            var u = q.RootElement.GetProperty("UserInfo");
            UserWrites.Add(u.GetProperty("employeeNo").GetString()!);
            Users[u.GetProperty("employeeNo").GetString()!] = (u.GetProperty("name").GetString()!, u.GetProperty("Valid").GetProperty("enable").GetBoolean());
            return Text("{}", "application/json");
        }
        if (path.EndsWith("/ISAPI/AccessControl/UserInfo/Delete", StringComparison.Ordinal))
        {
            using var q = JsonDocument.Parse(body);
            foreach (var e in q.RootElement.GetProperty("UserInfoDelCond").GetProperty("EmployeeNoList").EnumerateArray())
            {
                var no = e.GetProperty("employeeNo").GetString()!;
                UserDeletes.Add(no);
                Users.Remove(no);
                Faces.Remove(no);
            }
            return Text("{}", "application/json");
        }
        if (path.EndsWith("/ISAPI/AccessControl/Configuration/attendanceMode", StringComparison.Ordinal))
        {
            if (request.Method == HttpMethod.Get)
                return Text(JsonSerializer.Serialize(new { AttendanceMode = new { mode = AttendanceMode ?? "disable" } }), "application/json");
            using var doc = JsonDocument.Parse(body);
            AttendanceMode = doc.RootElement.GetProperty("AttendanceMode").GetProperty("mode").GetString();
            return Text("{}", "application/json");
        }
        if (path.Contains("/ISAPI/AccessControl/keyCfg/", StringComparison.Ordinal))
        {
            KeysWritten++;
            return Text("{}", "application/json");
        }
        if (path.EndsWith("/ISAPI/Intelligent/FDLib/FDSearch/Delete", StringComparison.Ordinal))
        {
            FaceDeletes++;
            return Text("{}", "application/json");
        }
        if (path.EndsWith("/ISAPI/Intelligent/FDLib/FDSearch", StringComparison.Ordinal))
        {
            var fpid = JsonDocument.Parse(body).RootElement.GetProperty("FPID").GetString()!;
            return Faces.Contains(fpid)
                ? Text(JsonSerializer.Serialize(new { numOfMatches = 1, MatchList = new[] { new { FPID = fpid, faceURL = $"/LOCALS/pic/{fpid}.jpg" } } }), "application/json")
                : Text(JsonSerializer.Serialize(new { numOfMatches = 0 }), "application/json");
        }
        if (path.StartsWith("/LOCALS/pic/", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(JpegOf(Path.GetFileNameWithoutExtension(path))) };
        if (path.EndsWith("/ISAPI/Intelligent/FDLib/FaceDataRecord", StringComparison.Ordinal))
        {
            // multipart: JSON qismida FPID — oddiy qidiruv yetadi (rasm baytlari tekshirilmaydi).
            var raw = Encoding.Latin1.GetString(await request.Content!.ReadAsByteArrayAsync(ct));
            var i = raw.IndexOf("\"FPID\":\"", StringComparison.Ordinal);
            var fpid = raw.Substring(i + 8, raw.IndexOf('"', i + 8) - i - 8);
            Faces.Add(fpid);
            FaceUploads++;
            return Text("{\"statusCode\":1,\"statusString\":\"ok\"}", "application/json");
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(path) };
    }

    private static HttpResponseMessage Text(string body, string type) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };
}
