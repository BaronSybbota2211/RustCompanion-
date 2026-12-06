using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace RustCompanion.Core.Net;

/// <summary>Вспомогательные функции для аватарок Steam.</summary>
public static class SteamAvatars
{
    /// <summary>Первый подходящий адрес аватарки (https) из списка: от крупной к мелкой. Не-https и мусор отбрасываются.</summary>
    public static string? Pick(params string?[] candidates)
    {
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c) && Uri.TryCreate(c.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps)
                return u.AbsoluteUri;
        return null;
    }

    private static readonly Regex XmlAvatarRx = new(@"<avatarFull>\s*(?:<!\[CDATA\[)?\s*(?<u>[^<\]\s]+)\s*(?:\]\]>)?\s*</avatarFull>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Адрес аватарки из публичного XML профиля (steamcommunity.com/profiles/ID?xml=1). Не требует ключа Steam Web API.</summary>
    public static string? ParseProfileXml(string? xml)
    {
        if (string.IsNullOrEmpty(xml)) return null;
        var m = XmlAvatarRx.Match(xml);
        return m.Success ? Pick(m.Groups["u"].Value) : null;
    }
}

/// <summary>
/// Аватарки игроков Steam по SteamID64 с кэшем в памяти. Сначала Steam Web API (если задан ключ, один запрос на всю команду),
/// для остальных — публичный XML профиля. Неудача кэшируется ненадолго, чтобы не опрашивать Steam при каждом обновлении интерфейса.
/// </summary>
public sealed class SteamAvatarService
{
    public static readonly TimeSpan SuccessTtl = TimeSpan.FromHours(6);
    public static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(5);
    private readonly ISteamStatusSource _steam; private readonly HttpClient? _http; private readonly IClock _clock;
    private readonly ConcurrentDictionary<ulong, (string? Url, DateTimeOffset At)> _cache = new();

    public SteamAvatarService(ISteamStatusSource steam, HttpClient? http, IClock clock) { _steam = steam; _http = http; _clock = clock; }

    /// <summary>Аватарка из кэша (без сетевых запросов), либо null.</summary>
    public string? TryGet(ulong steamId) => _cache.TryGetValue(steamId, out var e) ? e.Url : null;

    /// <summary>Запомнить известную аватарку (например, уже полученную при наблюдении).</summary>
    public void Remember(ulong steamId, string? url) { var u = SteamAvatars.Pick(url); if (u is not null) _cache[steamId] = (u, _clock.UtcNow); }

    private bool Fresh(ulong id) => _cache.TryGetValue(id, out var e) && _clock.UtcNow - e.At < (e.Url is null ? FailureTtl : SuccessTtl);

    /// <summary>Есть ли среди этих игроков те, для кого аватарку ещё стоит запрашивать.</summary>
    public bool NeedsLookup(IEnumerable<ulong> ids) => ids.Any(id => id != 0 && !Fresh(id));

    /// <summary>Загрузить недостающие аватарки. Возвращает true, если в кэше появилось что-то новое.</summary>
    public async Task<bool> EnsureAsync(IEnumerable<ulong> ids, CancellationToken ct = default)
    {
        var todo = ids.Where(id => id != 0).Distinct().Where(id => !Fresh(id)).ToList();
        if (todo.Count == 0) return false;
        var found = new HashSet<ulong>();
        try
        {
            var r = await _steam.GetStatusesAsync(todo.Select(i => i.ToString()).ToList(), ct);
            if (r.IsOk && r.Value is not null)
                foreach (var st in r.Value)
                    if (ulong.TryParse(st.SteamId, out var id) && st.AvatarUrl is { } url) { _cache[id] = (url, _clock.UtcNow); found.Add(id); }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { }

        if (_http is not null)
            foreach (var id in todo.Where(i => !found.Contains(i)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(10));
                    using var resp = await _http.GetAsync($"https://steamcommunity.com/profiles/{id}/?xml=1", cts.Token);
                    if (!resp.IsSuccessStatusCode) continue;
                    var url = SteamAvatars.ParseProfileXml(await resp.Content.ReadAsStringAsync(cts.Token));
                    if (url is not null) { _cache[id] = (url, _clock.UtcNow); found.Add(id); }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (HttpRequestException) { }
            }

        foreach (var id in todo.Where(i => !found.Contains(i))) _cache[id] = (TryGet(id), _clock.UtcNow);   // «не нашли»: прежняя аватарка (если была) остаётся, повтор через FailureTtl
        return found.Count > 0;
    }
}
