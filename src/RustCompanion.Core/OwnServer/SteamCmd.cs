using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Net.Security;
using System.Security.Authentication;
using System.Text.RegularExpressions;

namespace RustCompanion.Core.OwnServer;

public sealed record SteamCmdProgress(string Phase, double? Percent, string Line);
public enum SteamCmdOutcome { Success, Failed, Cancelled }
public sealed record SteamCmdResult(SteamCmdOutcome Outcome, string Message);

/// <summary>Настоящая установка Rust Dedicated Server (App ID 258550) через SteamCMD: анонимный вход, app_update, проверка файлов, прогресс.</summary>
public sealed class SteamCmdService
{
    public const string SteamCmdUrl = "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip";   // официальный установщик Valve
    /// <summary>Официальные адреса одного и того же установщика Valve: если один недоступен (SSL, блокировка, сбой), пробуем следующий. Только HTTPS: исполняемый файл по обычному HTTP не качаем.</summary>
    public static readonly string[] SteamCmdUrls =
    {
        SteamCmdUrl,
        "https://cdn.cloudflare.steamstatic.com/client/installer/steamcmd.zip",
        "https://cdn.akamai.steamstatic.com/client/installer/steamcmd.zip",
    };
    public const long MinFreeForInstall = 15L * 1024 * 1024 * 1024;
    public const long MinFreeForUpdate = 5L * 1024 * 1024 * 1024;

    private readonly OwnServerPaths _paths; private readonly HttpClient _http; private readonly bool _ownHttp;
    public SteamCmdService(OwnServerPaths paths, HttpClient? http = null) { _paths = paths; _ownHttp = http is null; _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) }; }

    /// <summary>Текст ошибки, если на диске недостаточно места (проверяется ближайшая существующая папка выбранного пути), иначе null.</summary>
    public static string? CheckFreeSpace(string path, long required)
    {
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(path));
            while (dir is not null && !dir.Exists) dir = dir.Parent;
            if (dir is null) return "Не удалось определить диск для установки.";
            var free = new DriveInfo(dir.FullName).AvailableFreeSpace;
            return free >= required ? null : $"Недостаточно места на диске: свободно {Gb(free)}, нужно не менее {Gb(required)}.";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return "Не удалось проверить свободное место: " + ex.Message; }
    }

    public static string Gb(long bytes) => (bytes / 1073741824.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " ГБ";

    public static string BuildArguments(string installDir, bool validate) =>
        $"+force_install_dir \"{installDir}\" +login anonymous +app_update {OwnServerPaths.AppId}{(validate ? " validate" : "")} +quit";

    /// <summary>Разбор строк SteamCMD: «Update state (0x61) downloading, progress: 45.23 (…)», «Success! App '258550' fully installed.», «Error! …».</summary>
    public static SteamCmdProgress? ParseLine(string line)
    {
        var t = line.Trim(); if (t.Length == 0) return null;
        var m = Regex.Match(t, @"Update state \((0x[0-9a-fA-F]+)\)\s*([^,]+?)\s*,\s*progress:\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var d = m.Groups[2].Value.ToLowerInvariant();
            var phase = d.Contains("download") ? "Загрузка" : d.Contains("verif") ? "Проверка файлов" : d.Contains("prealloc") ? "Подготовка места" : d.Contains("commit") ? "Применение обновления" : d.Contains("reconfig") ? "Настройка" : "Установка";
            return new SteamCmdProgress(phase, double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture), t);
        }
        if (Regex.IsMatch(t, @"Success!\s*App '?" + OwnServerPaths.AppId + @"'?\s*(fully installed|already up to date)", RegexOptions.IgnoreCase)) return new SteamCmdProgress("Готово", 100, t);
        if (t.StartsWith("Error!", StringComparison.OrdinalIgnoreCase) || t.StartsWith("ERROR!", StringComparison.Ordinal) || t.Contains("Failed to install", StringComparison.OrdinalIgnoreCase)) return new SteamCmdProgress("Ошибка", null, t);
        return new SteamCmdProgress("", null, t);
    }

    public static string ExplainError(string line)
    {
        var l = line.ToLowerInvariant();
        if (l.Contains("0x202") || l.Contains("0x212") || l.Contains("disk write") || l.Contains("no disk")) return "недостаточно места на диске или нет доступа на запись";
        if (l.Contains("0x402") || l.Contains("0x602") || l.Contains("timeout") || l.Contains("no connection")) return "загрузка прервана или нет соединения с сетью";
        return line.Trim();
    }

    /// <summary>Причина ошибки целиком: внутренние исключения (SSL, сброс соединения, сертификат) показываются через « → ».</summary>
    public static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException) if (!string.IsNullOrWhiteSpace(e.Message) && !parts.Contains(e.Message)) parts.Add(e.Message);
        return string.Join(" → ", parts.Take(3));
    }

    public static string BuildFailureMessage(IEnumerable<string> failures) =>
        "Не удалось скачать SteamCMD с официальных адресов Valve.\n" + string.Join("\n", failures.Select(f => " • " + f)) +
        "\nЧто сделать: проверьте дату и время Windows и подключение к интернету; временно отключите проверку HTTPS в антивирусе, прокси или VPN, которые подменяют сертификаты; " +
        "если адрес блокируется провайдером, скачайте https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip в браузере и нажмите «Указать SteamCMD вручную».";

    private HttpClient CreateClient(bool tls12Only) => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        SslOptions = tls12Only ? new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 } : new SslClientAuthenticationOptions()
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private async Task DownloadFileAsync(string url, string dest, bool tls12Only, CancellationToken ct)
    {
        var client = _ownHttp ? CreateClient(tls12Only) : _http;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromMinutes(3));
            await using var src = await client.GetStreamAsync(url, cts.Token).ConfigureAwait(false);
            await using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            await src.CopyToAsync(dst, 81920, cts.Token).ConfigureAwait(false);
        }
        finally { if (_ownHttp) client.Dispose(); }
    }

    /// <summary>Распаковывает steamcmd.zip в папку SteamCmd (с защитой от выхода за её пределы) и проверяет, что steamcmd.exe на месте.</summary>
    public void ExtractSteamCmdZip(string zipPath)
    {
        Directory.CreateDirectory(_paths.SteamCmd);
        var destFull = Path.GetFullPath(_paths.SteamCmd).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using (var z = ZipFile.OpenRead(zipPath))
            foreach (var e in z.Entries.Where(e => e.Name.Length > 0))
            {
                var target = Path.GetFullPath(Path.Combine(destFull, e.FullName));
                if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Небезопасный путь в архиве SteamCMD.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!); e.ExtractToFile(target, true);
            }
        if (!File.Exists(_paths.SteamCmdExe)) throw new InvalidDataException("В архиве нет steamcmd.exe.");
    }

    /// <summary>Ручная установка SteamCMD: пользователь указывает скачанный steamcmd.zip или steamcmd.exe.</summary>
    public void ImportSteamCmd(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Файл не найден.", path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".zip") { ExtractSteamCmdZip(path); return; }
        if (ext == ".exe" && Path.GetFileName(path).Equals("steamcmd.exe", StringComparison.OrdinalIgnoreCase) && new FileInfo(path).Length > 50_000)
        {
            Directory.CreateDirectory(_paths.SteamCmd); File.Copy(path, _paths.SteamCmdExe, true); return;
        }
        throw new InvalidDataException("Нужен файл steamcmd.zip или steamcmd.exe.");
    }

    /// <summary>Скачивает steamcmd.exe с официальных адресов Valve, если его ещё нет (один раз; повторно не скачивается). Перебирает зеркала и режимы TLS.</summary>
    public async Task EnsureSteamCmdAsync(IProgress<SteamCmdProgress>? progress, CancellationToken ct)
    {
        if (File.Exists(_paths.SteamCmdExe)) return;
        Directory.CreateDirectory(_paths.SteamCmd);
        var failures = new List<string>(); var zip = Path.Combine(_paths.SteamCmd, "steamcmd.zip.part");
        try
        {
            foreach (var url in SteamCmdUrls)
                foreach (var tls12 in _ownHttp ? new[] { false, true } : new[] { false })
                {
                    ct.ThrowIfCancellationRequested();
                    var label = new Uri(url).Host + (tls12 ? " (TLS 1.2)" : "");
                    progress?.Report(new SteamCmdProgress("Загрузка SteamCMD", null, "Скачиваю SteamCMD: " + label + "…"));
                    try { await DownloadFileAsync(url, zip, tls12, ct).ConfigureAwait(false); ExtractSteamCmdZip(zip); return; }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or AuthenticationException)
                    { failures.Add(label + ": " + Describe(ex)); }
                }
        }
        finally { try { if (File.Exists(zip)) File.Delete(zip); } catch (IOException) { } }
        throw new IOException(BuildFailureMessage(failures));
    }

    /// <summary>Устанавливает или обновляет сервер (validate=true — ещё и проверка файлов). Не качает заново то, что уже есть и актуально.</summary>
    public async Task<SteamCmdResult> InstallOrUpdateAsync(bool validate, IProgress<SteamCmdProgress>? progress, CancellationToken ct)
    {
        try
        {
            _paths.EnsureFolders(); Directory.CreateDirectory(_paths.DedicatedServer);
            var space = CheckFreeSpace(_paths.DedicatedServer, _paths.IsInstalled ? MinFreeForUpdate : MinFreeForInstall);
            if (space is not null) return new(SteamCmdOutcome.Failed, space);
            await EnsureSteamCmdAsync(progress, ct).ConfigureAwait(false);

            string? lastError = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (code, success, error) = await RunOnceAsync(validate, progress, ct).ConfigureAwait(false);
                lastError = error ?? lastError;
                if (success || (code == 0 && _paths.IsInstalled)) return new(SteamCmdOutcome.Success, "Rust Dedicated Server установлен и актуален.");
                if (error is not null) break;               // реальная ошибка Steam — повтор не поможет
                // при первом запуске SteamCMD обновляет сам себя и может завершиться кодом ≠ 0 — повторяем один раз
                progress?.Report(new SteamCmdProgress("Повтор", null, "SteamCMD завершился (код " + code + "), повторяю запуск…"));
            }
            return new(SteamCmdOutcome.Failed, lastError is null ? "SteamCMD не смог установить сервер. Проверьте подключение к интернету и повторите." : "SteamCMD: " + ExplainError(lastError));
        }
        catch (OperationCanceledException) { return new(SteamCmdOutcome.Cancelled, "Загрузка отменена. Скачанная часть сохранена, следующая загрузка продолжится с этого места."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return new(SteamCmdOutcome.Failed, "Ошибка загрузки: " + ex.Message); }
    }

    private async Task<(int Code, bool Success, string? Error)> RunOnceAsync(bool validate, IProgress<SteamCmdProgress>? progress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_paths.SteamCmdExe, BuildArguments(_paths.DedicatedServer, validate))
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _paths.SteamCmd, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        using var p = Process.Start(psi) ?? throw new IOException("Не удалось запустить SteamCMD.");
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch (Exception) { } });
        var success = false; string? error = null;
        void Handle(string line)
        {
            var pr = ParseLine(line); if (pr is null) return;
            if (pr.Phase == "Готово") success = true;
            if (pr.Phase == "Ошибка") error = pr.Line;
            progress?.Report(pr);
        }
        var t1 = ReadChunksAsync(p.StandardOutput, Handle); var t2 = ReadChunksAsync(p.StandardError, Handle);
        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await Task.WhenAll(t1, t2).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, success, error);
    }

    /// <summary>SteamCMD обновляет прогресс на одной строке через «\r», поэтому читаем посимвольно и режем по \r и \n.</summary>
    private static async Task ReadChunksAsync(StreamReader r, Action<string> onLine)
    {
        var sb = new StringBuilder(); var buf = new char[512]; int n;
        while ((n = await r.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            for (var i = 0; i < n; i++)
            {
                if (buf[i] is '\r' or '\n') { if (sb.Length > 0) { onLine(sb.ToString()); sb.Clear(); } }
                else sb.Append(buf[i]);
            }
        if (sb.Length > 0) onLine(sb.ToString());
    }

    /// <summary>Номер сборки установленного сервера из appmanifest (для показа в интерфейсе).</summary>
    public static string? ReadBuildId(string manifestPath)
    {
        try { var m = Regex.Match(File.ReadAllText(manifestPath), "\"buildid\"\\s*\"(\\d+)\""); return m.Success ? m.Groups[1].Value : null; }
        catch (IOException) { return null; }
    }
}
