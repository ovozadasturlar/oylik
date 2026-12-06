using Oylik.Desktop.ViewModels;

namespace Oylik.Desktop.V2;

/// <summary>
/// Server yozuvi qatori (B2): <see cref="Confirmed"/> — server tasdiqlagan holat; <see cref="Line"/> — ko'rinish: tasdiqlangan +
/// hali javobi kelmagan optimistik o'zgarishlar (navbat tartibida). Yozuvlar <see cref="Tail"/> bo'yicha ketma-ket (RowVersion
/// zanjiri). Tahrirdagi katak <see cref="GridRowViewModel.IsEditing"/> bilan himoyalanadi (turtki terilayotgan matnni bosmaydi).
/// </summary>
public abstract class OptimisticRow<T> : GridRowViewModel where T : class
{
    private readonly List<(object Token, Func<T, T> Apply)> _pending = [];

    protected OptimisticRow(T confirmed)
    {
        Confirmed = confirmed;
        Line = confirmed;
    }

    public T Confirmed { get; private set; }
    public T Line { get; private set; }

    /// <summary>Shu qatorning oxirgi yozuvi (keyingisi undan keyin yuboriladi).</summary>
    internal Task Tail { get; set; } = Task.CompletedTask;

    public bool HasPendingSaves => _pending.Count > 0;

    internal object Push(Func<T, T> apply)
    {
        var token = new object();
        _pending.Add((token, apply));
        Recompute();
        return token;
    }

    /// <summary>Yozuv tugadi: <paramref name="server"/> — yangi tasdiqlangan holat (null — xato, o'zgarish qaytariladi).</summary>
    internal void Pop(object token, T? server)
    {
        _pending.RemoveAll(p => p.Token == token);
        if (server is not null)
            Confirmed = server;
        Recompute();
    }

    /// <summary>Serverdan yangi holat (qayta o'qish / to'qnashuv): navbatdagi optimistik o'zgarishlar ustida qoladi.</summary>
    internal void Accept(T server)
    {
        Confirmed = server;
        Recompute();
    }

    private void Recompute()
    {
        var line = Confirmed;
        foreach (var (_, apply) in _pending)
            line = apply(line);
        Line = line;
        Refresh();
    }

    public void RefreshAll() => Refresh();
}
