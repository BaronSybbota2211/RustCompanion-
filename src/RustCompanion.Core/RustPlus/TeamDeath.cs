using RustCompanion.Core.Models;
using RustCompanion.Core.Services;

namespace RustCompanion.Core.RustPlus;

/// <summary>
/// Сообщает в Team Chat о смерти игрока команды (в том числе пользователя приложения): имя, квадрат и время. Данные берутся из Rust+ (getTeamInfo / push «команда изменилась»):
/// смерть — это переход «жив → мёртв» у участника команды. Первое наблюдение после подключения только запоминается (уже мёртвые не объявляются),
/// а если связь пропадала надолго, состояние тоже запоминается заново, чтобы не объявлять смерть задним числом.
/// Если в чате уже есть такое же сообщение от другого пользователя приложения, повтор не отправляется.
/// </summary>
public sealed class RustPlusTeamDeathService
{
    private sealed record Track(bool? Alive, double? X, double? Y, bool Announced);

    private readonly Func<string, CancellationToken, Task<RpResult>> _send;
    private readonly Func<AppSettings> _settings; private readonly IClock _clock; private readonly Func<int?> _mapSize;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay; private readonly Func<TimeSpan> _jitter; private readonly DiagnosticsService? _diag;
    private readonly object _lock = new();
    private readonly Dictionary<ulong, Track> _tracks = new();
    private readonly List<(DateTimeOffset At, string Text)> _recentChat = new();
    private long _serverId = -1; private DateTimeOffset _lastSeen;

    public RustPlusTeamDeathService(RustPlusManager manager, ISettingsProvider settings, IClock clock, DiagnosticsService? diag = null)
        : this((t, ct) => manager.SendMessageAsync(t, ct), () => settings.Current, clock, () => manager.Snapshot.Info?.MapSize,
               (t, ct) => Task.Delay(t, ct), () => TimeSpan.FromMilliseconds(Random.Shared.Next(300, 3000)), diag)
    {
        manager.TeamUpdated += (srv, team) => _ = HandleAsync(srv.Id, team);
        manager.ChatMessage += m => RememberChat(m.Text);
    }

    public RustPlusTeamDeathService(Func<string, CancellationToken, Task<RpResult>> send, Func<AppSettings> settings, IClock clock, Func<int?> mapSize,
        Func<TimeSpan, CancellationToken, Task> delay, Func<TimeSpan> jitter, DiagnosticsService? diag = null)
    { _send = send; _settings = settings; _clock = clock; _mapSize = mapSize; _delay = delay; _jitter = jitter; _diag = diag; }

    public void RememberChat(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_lock) { _recentChat.Add((_clock.UtcNow, text.Trim())); if (_recentChat.Count > 50) _recentChat.RemoveAt(0); }
    }

    /// <summary>Обрабатывает свежий состав команды; возвращает отправленные сообщения (для проверки в тестах).</summary>
    public async Task<IReadOnlyList<string>> HandleAsync(long serverId, RpTeam team, CancellationToken ct = default)
    {
        var now = _clock.UtcNow; var died = new List<(RpMember M, double? X, double? Y)>();
        lock (_lock)
        {
            if (serverId != _serverId || now - _lastSeen > TimeSpan.FromSeconds(90)) { _tracks.Clear(); _serverId = serverId; }   // новое подключение или долгий разрыв — начинаем наблюдение заново
            _lastSeen = now;
            foreach (var m in team.Members)
            {
                _tracks.TryGetValue(m.SteamId, out var prev);
                var isDeath = prev is { Alive: true, Announced: false } && m.Alive == false;
                // позиция смерти: то, что вернул Rust+ (если она осмысленна), иначе последняя известная позиция живого игрока
                var hasPos = m.X is not null && m.Y is not null && !(m.X == 0 && m.Y == 0);
                var x = hasPos ? m.X : prev?.X; var y = hasPos ? m.Y : prev?.Y;
                if (isDeath) died.Add((m, x, y));
                var alive = m.Alive ?? prev?.Alive;
                _tracks[m.SteamId] = new Track(alive, alive == true ? (hasPos ? m.X : prev?.X) : x, alive == true ? (hasPos ? m.Y : prev?.Y) : y, alive == false && (isDeath || prev?.Announced == true));
            }
        }
        var sent = new List<string>();
        if (died.Count == 0 || !_settings().TeamDeathAnnounce) return sent;
        foreach (var d in died)
        {
            var text = Format(d.M.Name, RpGrid.Cell(d.X, d.Y, _mapSize()), now);
            try { await _delay(_jitter(), ct); } catch (OperationCanceledException) { throw; }
            if (AlreadyAnnounced(text)) { _diag?.Record("Rust+", SourceState.Ok, "Смерть: такое сообщение уже есть в чате, повтор не отправляется"); continue; }
            var r = await _send(text, ct);
            if (r.Ok) { sent.Add(text); RememberChat(text); _diag?.Record("Rust+", SourceState.Ok, "В Team Chat отправлено: " + text); }
            else _diag?.Record("Rust+", SourceState.Error, "Смерть: сообщение не отправлено — " + (r.Message ?? r.Code));
        }
        return sent;
    }

    private bool AlreadyAnnounced(string text)
    {
        var from = _clock.UtcNow - TimeSpan.FromSeconds(30);
        lock (_lock) return _recentChat.Any(c => c.At >= from && string.Equals(c.Text, text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>«Смерть: Имя — квадрат K12, 14:05». Время — местное; без квадрата (нет координат или карты) — «Смерть: Имя — 14:05».</summary>
    public static string Format(string name, string? cell, DateTimeOffset utcNow)
    {
        var clean = new string((name ?? "?").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0) clean = "?";
        if (clean.Length > 40) clean = clean[..40];
        var time = utcNow.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return cell is null ? $"Смерть: {clean} — {time}" : $"Смерть: {clean} — квадрат {cell}, {time}";
    }
}
