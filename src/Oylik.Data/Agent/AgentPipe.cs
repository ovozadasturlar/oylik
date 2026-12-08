using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Oylik.Data.Agent;

/// <summary>
/// Bosqich 8 §4: xizmat (worker) ↔ tray (UI) lokal kanali — named pipe, faqat shu kompyuter (Administrators, SYSTEM, interaktiv
/// foydalanuvchi). Protokol: bitta ulanish = bitta so'rov qatori (<c>status</c> | <c>wake</c> | <c>ping</c> | <c>settings</c>) → bitta JSON qator javob.
/// Sozlama kanal orqali YUBORILMAYDI — tray agent.json/agent.secrets/agent.db ga o'zi yozadi (xizmat faylni kuzatadi, holatni har
/// tick'da qayta o'qiydi); <c>wake</c> — «hozir tick qil» turtkisi. Pipe nomi agent.db yo'liga bog'liq (boshqa OYLIK_HOME — boshqa kanal).
/// 0.3.4 A1: qo'shimcha ikki kompyuter bo'yicha kanal — <see cref="EngineName"/> (dvigatel; <c>ping</c> uning papkasini aytadi) va
/// <see cref="TrayName"/> (tray UI; <c>settings</c> — «Sozlamalar…» oynasini ochadi: ikkinchi ishga tushirish shuni so'rab chiqadi).
/// </summary>
public static class AgentPipe
{
    public const string StatusCommand = "status";
    public const string WakeCommand = "wake";
    public const string PingCommand = "ping";
    public const string SettingsCommand = "settings";

    /// <summary>Dvigatelning kompyuter bo'yicha kanali (papkadan mustaqil).</summary>
    public const string EngineName = "Oylik.Agent.Engine";

    /// <summary>Tray UI'ning kompyuter bo'yicha kanali (papkadan mustaqil).</summary>
    public const string TrayName = "Oylik.Agent.Tray";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary><c>Oylik.Agent.{xesh}</c> — xesh agent.db to'liq yo'lidan (AgentLock bilan bir xil usul).</summary>
    public static string NameFor(string dbPath)
    {
        var full = Path.GetFullPath(dbPath).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16];
        return $"Oylik.Agent.{hash}";
    }

    public static string NameFor(AppPaths paths) => NameFor(AgentStore.PathOf(paths));
}

/// <summary><c>ping</c> javobi. <paramref name="Home"/> — jarayonning papkasi (tray dvigatel papkasini shundan oladi).</summary>
public sealed record AgentPipePing(int Pid, string Version, string Mode, string? Home = null);

/// <summary>
/// Xizmat/worker tomoni: so'rovlarga javob beradi. <paramref name="status"/> — joriy holat surati; <paramref name="wake"/> — tray
/// «sozlama o'zgardi/tick qil» dedi (sikl uyg'onadi, holat/sirlar qayta o'qiladi); <paramref name="settings"/> — tray UI'da «Sozlamalar…»
/// oynasini ochish (UI'siz jarayonda null — <c>{"ok":false}</c>).
/// </summary>
public sealed class AgentPipeServer(string name, Func<AgentStatus> status, Action wake, string mode, Action<string>? log = null, Action? settings = null,
    string? home = null) : IDisposable
{
    private readonly Action<string> _log = log ?? (_ => { });
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public string Name => name;

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_cts.Token));

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = Create(name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"Agent kanali ({name}) ochilmadi: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            try
            {
                await server.WaitForConnectionAsync(ct);
                await ServeAsync(server, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _log($"Agent kanali: {ex.Message}");
            }
            finally
            {
                await server.DisposeAsync();
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var line = (await reader.ReadLineAsync(timeout.Token))?.Trim();
        string response;
        switch (line)
        {
            case AgentPipe.StatusCommand:
                response = JsonSerializer.Serialize(status(), AgentPipe.Json);
                break;
            case AgentPipe.WakeCommand:
                wake();
                response = "{\"ok\":true}";
                break;
            case AgentPipe.PingCommand:
                response = JsonSerializer.Serialize(new AgentPipePing(Environment.ProcessId, typeof(AgentPipeServer).Assembly.GetName().Version?.ToString(3) ?? "0", mode, home), AgentPipe.Json);
                break;
            case AgentPipe.SettingsCommand:
                settings?.Invoke();
                response = settings is null ? "{\"ok\":false}" : "{\"ok\":true}";
                break;
            default:
                response = "{\"error\":\"noma'lum buyruq\"}";
                break;
        }
        var bytes = Encoding.UTF8.GetBytes(response + "\n");
        await server.WriteAsync(bytes, timeout.Token);
        await server.FlushAsync(timeout.Token);
        if (OperatingSystem.IsWindows())
            server.WaitForPipeDrain();
    }

    /// <summary>Windows: ACL — Administrators va SYSTEM to'liq, interaktiv foydalanuvchi o'qish/yozish; tarmoqdan kirish yo'q.</summary>
    private static NamedPipeServerStream Create(string name)
    {
        if (!OperatingSystem.IsWindows())
            return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _cts.Dispose();
    }
}

/// <summary>Tray tomoni: xizmatga so'rov. Xizmat yo'q/javob bermasa — null/false (otilmaydi).</summary>
public sealed class AgentPipeClient(string name)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1500);

    public string Name => name;

    public Task<AgentStatus?> GetStatusAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        RequestAsync<AgentStatus>(AgentPipe.StatusCommand, timeout, ct);

    public async Task<bool> WakeAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        await RequestRawAsync(AgentPipe.WakeCommand, timeout, ct) is { } r && r.Contains("\"ok\":true", StringComparison.Ordinal);

    public Task<AgentPipePing?> PingAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        RequestAsync<AgentPipePing>(AgentPipe.PingCommand, timeout, ct);

    /// <summary>Tray UI'da «Sozlamalar…» oynasini ochish; ochdi — true, kanal yo'q/UI'siz — false.</summary>
    public async Task<bool> OpenSettingsAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        await RequestRawAsync(AgentPipe.SettingsCommand, timeout, ct) is { } r && r.Contains("\"ok\":true", StringComparison.Ordinal);

    /// <summary>Xizmat shu kanalda tirikmi (qisqa kutish).</summary>
    public async Task<bool> IsReachableAsync(TimeSpan? timeout = null, CancellationToken ct = default) => await PingAsync(timeout, ct) is not null;

    private async Task<T?> RequestAsync<T>(string command, TimeSpan? timeout, CancellationToken ct) where T : class
    {
        var raw = await RequestRawAsync(command, timeout, ct);
        if (raw is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(raw, AgentPipe.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<string?> RequestRawAsync(string command, TimeSpan? timeout, CancellationToken ct)
    {
        var limit = timeout ?? DefaultTimeout;
        try
        {
            await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(limit);
            await client.ConnectAsync(cts.Token);
            var request = Encoding.UTF8.GetBytes(command + "\n");
            await client.WriteAsync(request, cts.Token);
            await client.FlushAsync(cts.Token);
            using var reader = new StreamReader(client, Encoding.UTF8, false, 4096, leaveOpen: true);
            return await reader.ReadLineAsync(cts.Token);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }
}
