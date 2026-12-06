namespace Oylik.Data.Agent;

/// <summary>Agent holatining umumiy darajasi (tray ikonasi rangi).</summary>
public enum AgentHealth
{
    /// <summary>Hali birinchi tick bo'lmagan.</summary>
    Starting,

    /// <summary>Terminal ulangan, server (sozlangan bo'lsa) sinxron.</summary>
    Ok,

    /// <summary>Ishlayapti, lekin nimadir yetishmaydi: terminal o'chiq yoki server xatosi.</summary>
    Warning,

    /// <summary>Terminal yoqilgan, lekin topilmadi/ulanmadi.</summary>
    Error,
}

/// <summary>
/// Bosqich 2: agentning joriy holati — o'zgarmas surat (boshqa oqimdan, masalan tray UI'dan, xavfsiz o'qiladi).
/// Parol/kalit/ism yo'q: faqat vaqt, son va xato matni.
/// </summary>
/// <summary>Bitta terminal holati (nom — eshik, onlayn, xato, soat farqi, oxirgi so'rov).</summary>
public sealed record TerminalLine(string Key, string Name, bool Online, string? Error, int? ClockDriftSec, DateTimeOffset? LastPollAt);

public sealed record AgentStatus
{
    public static readonly AgentStatus Initial = new();

    /// <summary>Settings.Language ("uz-Latn"/"uz-Cyrl"/"ru") — tray matnlari shu tilda.</summary>
    public string? Language { get; init; }

    public bool TerminalEnabled { get; init; }
    public bool TerminalConnected { get; init; }

    /// <summary>Oxirgi muvaffaqiyatli terminal so'rovi.</summary>
    public DateTimeOffset? LastPollAt { get; init; }

    public string? TerminalError { get; init; }

    /// <summary>Bugun (mahalliy sana) bazadagi bekor qilinmagan davomat voqealari.</summary>
    public int TodayEvents { get; init; }

    public bool ServerConfigured { get; init; }
    public DateTimeOffset? LastSyncAt { get; init; }
    public string? SyncError { get; init; }

    /// <summary>Bosqich 4: SignalR real-time kanal holati (Off — o'chiq yoki server sozlanmagan).</summary>
    public Oylik.Data.Sync.RealtimeState Realtime { get; init; }

    /// <summary>Eskirgan (Bosqich 8 5.2 dan agent hamma yoqilgan terminal bilan ishlaydi) — doim 0.</summary>
    public int WaitingTerminals { get; init; }

    /// <summary>Bosqich 8: har yoqilgan terminal holati (tray/oyna uchun).</summary>
    public IReadOnlyList<TerminalLine> Terminals { get; init; } = [];

    public int TerminalsOnline => Terminals.Count(t => t.Online);
    public int TerminalsTotal => Terminals.Count;

    /// <summary>Bosqich 8: agent.json xatosi («agent.json 12-qator: …») — oxirgi to'g'ri sozlama bilan ishlanmoqda; null — fayl to'g'ri.</summary>
    public string? ConfigError { get; init; }

    /// <summary>Holat yangilangan vaqt (null — hali tick bo'lmagan).</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    public AgentHealth Health =>
        UpdatedAt is null ? AgentHealth.Starting
        : TerminalEnabled && !TerminalConnected ? AgentHealth.Error
        : !TerminalEnabled || SyncError is not null || ConfigError is not null ? AgentHealth.Warning
        : AgentHealth.Ok;
}
