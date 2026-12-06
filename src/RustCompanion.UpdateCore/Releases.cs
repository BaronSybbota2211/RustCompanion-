using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RustCompanion.Updates;

/// <summary>Файл релиза GitHub (asset). Sha256 — из поля digest, если GitHub его вернул.</summary>
public sealed record ReleaseAsset(string Name, string Url, long Size, string? Sha256);

/// <summary>Релиз: версия, архив с программой и, если есть, отдельный файл контрольных сумм.</summary>
public sealed record ReleaseInfo(Version Version, string Tag, string? Notes, ReleaseAsset Package, ReleaseAsset? ChecksumFile);

public enum LatestKind { Ok, NoReleases, RateLimited, NetworkError, BadResponse }

public sealed record LatestResult(LatestKind Kind, string Message, ReleaseInfo? Info = null);

/// <summary>Разбор ответа GitHub Releases API. Источник обновлений — только релизы репозитория (а не ветки и не случайные файлы).</summary>
public static class GitHubReleases
{
    public const string Owner = "BaronSybbota2211";
    public const string Repo = "Wipe-Nexus";
    /// <summary>Прежнее имя репозитория (до смены бренда на Wipe Nexus). Нужно, пока владелец ещё не переименовал репозиторий (запрос уходит туда после 404 по новому имени),
    /// и потому что GitHub отдаёт ссылки на файлы с тем именем, под которым релиз был опубликован.</summary>
    public const string LegacyRepo = "RustCompanion-";

    public static string LatestApiUrl(string owner = Owner, string repo = Repo) => $"https://api.github.com/repos/{owner}/{repo}/releases/latest";
    public static string DownloadPrefix(string owner = Owner, string repo = Repo) => $"https://github.com/{owner}/{repo}/releases/download/";

    /// <summary>Файл принадлежит релизам нашего репозитория. Для репозитория по умолчанию допускается и прежний адрес (RustCompanion-): чужие репозитории и сайты по-прежнему отклоняются.</summary>
    public static bool IsReleaseUrl(string? url, string owner = Owner, string repo = Repo)
    {
        if (string.IsNullOrEmpty(url)) return false;
        if (url.StartsWith(DownloadPrefix(owner, repo), StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(owner, Owner, StringComparison.OrdinalIgnoreCase) && string.Equals(repo, Repo, StringComparison.OrdinalIgnoreCase)
            && url.StartsWith(DownloadPrefix(owner, LegacyRepo), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>«v1.27.0», «1.27», «V2.0.1-beta» → Version с четырьмя компонентами (1.27.0.0), чтобы версии сравнивались единообразно.</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        var m = Regex.Match(text ?? "", @"(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success) return false;
        int P(int g) => m.Groups[g].Success && int.TryParse(m.Groups[g].Value, out var n) && n is >= 0 and < 100000 ? n : 0;
        if (!int.TryParse(m.Groups[1].Value, out var major) || major is < 0 or >= 100000) return false;
        version = new Version(major, P(2), P(3), P(4));
        return true;
    }

    public static Version Normalize(Version v) => new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

    public static (ReleaseInfo? Info, string? Error) Parse(string json, string owner = Owner, string repo = Repo)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "неожиданный ответ GitHub");
            if (Bool(root, "draft") || Bool(root, "prerelease")) return (null, "последний релиз помечен как черновик или предварительный");
            var tag = Str(root, "tag_name");
            if (!TryParseVersion(tag, out var version)) return (null, $"не удалось определить версию из тега «{tag}»");
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return (null, "в релизе нет файлов");
            var list = new List<ReleaseAsset>();
            foreach (var a in assets.EnumerateArray())
            {
                var name = Str(a, "name"); var url = Str(a, "browser_download_url");
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
                if (!IsReleaseUrl(url, owner, repo)) continue;   // только файлы релизов этого репозитория
                var size = a.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var l) ? l : 0;
                var digest = Str(a, "digest");
                var sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && IsHex64(digest[7..]) ? digest[7..].ToLowerInvariant() : null;
                list.Add(new ReleaseAsset(name, url, size, sha));
            }
            var packages = list.Where(a => Regex.IsMatch(a.Name, @"^RustCompanion.*\.zip$", RegexOptions.IgnoreCase) && !a.Name.Contains("source", StringComparison.OrdinalIgnoreCase)).ToList();
            var package = packages.FirstOrDefault(a => a.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)) ?? packages.FirstOrDefault();
            if (package is null) return (null, "в релизе нет архива RustCompanion*.zip");
            var checksum = list.FirstOrDefault(a => a.Name.Equals(package.Name + ".sha256", StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(a => a.Name.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase) || a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
            var notes = Str(root, "body"); if (notes is { Length: > 1500 }) notes = notes[..1500] + "…";
            return (new ReleaseInfo(version, tag!, notes, package, checksum), null);
        }
        catch (JsonException) { return (null, "ответ GitHub не разобран"); }
    }

    public static bool IsHex64(string? s) => s is { Length: 64 } && s.All(Uri.IsHexDigit);

    /// <summary>Ищет сумму файла в тексте: строки «HEX  имя» (формат sha256sum) или единственный HEX.</summary>
    public static string? FindChecksum(string text, string fileName)
    {
        var trimmed = text.Trim();
        if (IsHex64(trimmed)) return trimmed.ToLowerInvariant();
        foreach (var line in text.Split('\n'))
        {
            var m = Regex.Match(line.Trim(), @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
            if (m.Success && string.Equals(Path.GetFileName(m.Groups[2].Value.Trim()), fileName, StringComparison.OrdinalIgnoreCase)) return m.Groups[1].Value.ToLowerInvariant();
        }
        var single = Regex.Match(trimmed, @"^([0-9a-fA-F]{64})\b");
        return single.Success && trimmed.Split('\n').Length == 1 ? single.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static string? Str(JsonElement o, string n) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>Сетевая часть: запрос последнего релиза и скачивание архива с проверкой адреса.</summary>
public sealed class UpdateClient : IDisposable
{
    private readonly HttpClient _http; private readonly bool _own; private readonly string _owner, _repo;
    public const long MaxPackageBytes = 600L * 1024 * 1024;

    public UpdateClient(HttpClient? http = null, string owner = GitHubReleases.Owner, string repo = GitHubReleases.Repo)
    {
        _own = http is null; _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(15) }; _owner = owner; _repo = repo;
        if (!_http.DefaultRequestHeaders.UserAgent.Any()) _http.DefaultRequestHeaders.UserAgent.ParseAdd("RustCompanion-Updater/1.0");
    }

    public async Task<LatestResult> GetLatestAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(30));
            var first = await SendLatestAsync(_repo, cts.Token).ConfigureAwait(false);
            // Репозиторий ещё не переименован в Wipe Nexus: ищем последний релиз под прежним именем (после переименования GitHub сам перенаправляет старый адрес).
            if (first.StatusCode == HttpStatusCode.NotFound && _repo == GitHubReleases.Repo && string.Equals(_owner, GitHubReleases.Owner, StringComparison.OrdinalIgnoreCase))
            { first.Dispose(); first = await SendLatestAsync(GitHubReleases.LegacyRepo, cts.Token).ConfigureAwait(false); }
            using var resp = first;
            if (resp.StatusCode == HttpStatusCode.NotFound) return new(LatestKind.NoReleases, "В репозитории пока нет опубликованных релизов.");
            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return new(LatestKind.RateLimited, "GitHub временно ограничил число запросов. Повторите проверку позже.");
            if (!resp.IsSuccessStatusCode) return new(LatestKind.BadResponse, $"GitHub ответил кодом {(int)resp.StatusCode}.");
            var (info, error) = GitHubReleases.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false), _owner, _repo);
            return info is null ? new(LatestKind.BadResponse, "Последний релиз непригоден для обновления: " + error) : new(LatestKind.Ok, "Релиз найден.", info);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(LatestKind.NetworkError, "GitHub не ответил вовремя."); }
        catch (HttpRequestException ex) { return new(LatestKind.NetworkError, "Нет соединения с GitHub: " + ex.Message); }
    }

    private async Task<HttpResponseMessage> SendLatestAsync(string repo, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, GitHubReleases.LatestApiUrl(_owner, repo));
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        return await _http.SendAsync(req, ct).ConfigureAwait(false);
    }

    /// <summary>Скачивает файл релиза в <paramref name="destFile"/> (через временный .part). Адрес и итоговый хост проверяются.</summary>
    public async Task DownloadAsync(ReleaseAsset asset, string destFile, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        if (!GitHubReleases.IsReleaseUrl(asset.Url, _owner, _repo)) throw new InvalidOperationException("Адрес файла не относится к релизам репозитория.");
        var part = destFile + ".part";
        try
        {
            using var resp = await _http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var host = resp.RequestMessage?.RequestUri?.Host ?? "";
            if (!(host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Загрузка перенаправлена на посторонний адрес: " + host);
            var total = resp.Content.Headers.ContentLength ?? asset.Size;
            if (total > MaxPackageBytes) throw new InvalidOperationException("Файл обновления слишком большой.");
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buf = new byte[81920]; long done = 0; int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false); done += n;
                    if (done > MaxPackageBytes) throw new InvalidOperationException("Файл обновления слишком большой.");
                    progress?.Report((done, total));
                }
                if (asset.Size > 0 && done != asset.Size) throw new IOException($"Скачано {done} байт вместо {asset.Size}: загрузка прервана.");
            }
            File.Move(part, destFile, true);
        }
        finally { try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { } }
    }

    public async Task<string> DownloadTextAsync(ReleaseAsset asset, CancellationToken ct)
    {
        if (!GitHubReleases.IsReleaseUrl(asset.Url, _owner, _repo)) throw new InvalidOperationException("Адрес файла не относится к релизам репозитория.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(30));
        var s = await _http.GetStringAsync(asset.Url, cts.Token).ConfigureAwait(false);
        return s.Length > 200_000 ? s[..200_000] : s;
    }

    public void Dispose() { if (_own) _http.Dispose(); }
}
