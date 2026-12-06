using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;

namespace RustCompanion.Core.OwnServer;

public sealed record SteamCmdProgress(string Phase, double? Percent, string Line);
public enum SteamCmdOutcome { Success, Failed, Cancelled }
public sealed record SteamCmdResult(SteamCmdOutcome Outcome, string Message);

/// <summary>
/// Установка Rust Dedicated Server (App ID 258550) через SteamCMD. Порядок и способы взяты из рабочего комплекта запуска (INSTALL_SERVER.bat):
/// SteamCMD скачивается через PowerShell Invoke-WebRequest с steamcdn-a.akamaihd.net, затем «+force_install_dir … +login anonymous +app_update 258550 validate +quit».
/// Запасные пути: официальные зеркала Valve через HttpClient с докачкой, ручной выбор steamcmd.zip/exe. Прогресс берётся из журналов SteamCMD и манифеста Steam.
/// </summary>
public sealed class SteamCmdService
{
    public const string SteamCmdUrl = "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip";   // официальный установщик Valve (Valve Developer Community)
    /// <summary>Официальные адреса одного и того же установщика: если один недоступен (SSL, блокировка, сбой), пробуем следующий. Только HTTPS.</summary>
    public static readonly string[] SteamCmdUrls =
    {
        SteamCmdUrl,
        "https://cdn.cloudflare.steamstatic.com/client/installer/steamcmd.zip",
        "https://cdn.akamai.steamstatic.com/client/installer/steamcmd.zip",
    };
    public const long MinFreeForInstall = 15L * 1024 * 1024 * 1024;
    public const long MinFreeForUpdate = 5L * 1024 * 1024 * 1024;
    private const long MinSteamCmdExeBytes = 50_000;
    private static readonly string[] AllowedHostSuffixes = { ".akamaihd.net", ".steamstatic.com", ".steampowered.com" };

    private readonly OwnServerPaths _paths; private readonly HttpClient _http; private readonly bool _ownHttp; private readonly TimeSpan _retryDelay;

    /// <param name="http">Для тестов: подставленный клиент. Тогда PowerShell и режимы TLS не используются.</param>
    public SteamCmdService(OwnServerPaths paths, HttpClient? http = null, TimeSpan? retryDelay = null)
    { _paths = paths; _ownHttp = http is null; _http = http ?? new HttpClient(); _retryDelay = retryDelay ?? TimeSpan.FromSeconds(2); }

    private string PartFile => Path.Combine(_paths.SteamCmd, "steamcmd.zip.part");
    private string LogsDir => Path.Combine(_paths.SteamCmd, "logs");

    /// <summary>Сколько байт steamcmd.zip уже скачано (частичный файл сохраняется при отмене и сбое и докачивается).</summary>
    public long PartialBytes => File.Exists(PartFile) ? new FileInfo(PartFile).Length : 0;

    /// <summary>SteamCMD уже выполнил первый запуск и скачал свои компоненты (steamclient.dll / папка package).</summary>
    public bool IsSteamCmdInitialized => File.Exists(Path.Combine(_paths.SteamCmd, "steamclient.dll")) || Directory.Exists(Path.Combine(_paths.SteamCmd, "package"));

    // ---------------- чистые функции (тестируются без сети) ----------------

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

    /// <summary>Журнал SteamCMD (console_log.txt) начинает строки с временной метки «[2026-01-01 10:00:00] » — для разбора она отбрасывается.</summary>
    public static string StripLogTimestamp(string line) => Regex.Replace(line, @"^\s*\[\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}\]\s*", "");

    /// <summary>Разбор строк SteamCMD: «Update state (0x61) downloading, progress: 45.23 (…)», «Success! App '258550' fully installed.», «Error! …».</summary>
    public static SteamCmdProgress? ParseLine(string line)
    {
        var t = StripLogTimestamp(line).Trim(); if (t.Length == 0) return null;
        var m = Regex.Match(t, @"Update state \((0x[0-9a-fA-F]+)\)\s*([^,]+?)\s*,\s*progress:\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var d = m.Groups[2].Value.ToLowerInvariant();
            var phase = d.Contains("download") ? "Загрузка" : d.Contains("verif") ? "Проверка файлов" : d.Contains("prealloc") ? "Подготовка места" : d.Contains("commit") ? "Применение обновления" : d.Contains("reconfig") ? "Настройка" : "Установка";
            return new SteamCmdProgress(phase, double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture), t);
        }
        if (Regex.IsMatch(t, @"Success!\s*App '?" + OwnServerPaths.AppId + @"'?\s*(fully installed|already up to date)", RegexOptions.IgnoreCase)) return new SteamCmdProgress("Готово", 100, t);
        if (t.StartsWith("Error!", StringComparison.OrdinalIgnoreCase) || t.Contains("Failed to install", StringComparison.OrdinalIgnoreCase)) return new SteamCmdProgress("Ошибка", null, t);
        return new SteamCmdProgress("", null, t);
    }

    public static string ExplainError(string line)
    {
        var l = line.ToLowerInvariant();
        if (l.Contains("0x202") || l.Contains("0x212") || l.Contains("disk write") || l.Contains("no disk")) return "недостаточно места на диске или нет доступа на запись";
        if (l.Contains("0x402") || l.Contains("0x602") || l.Contains("timeout") || l.Contains("no connection")) return "загрузка прервана или нет соединения с сетью";
        return line.Trim();
    }

    /// <summary>Процент по манифесту Steam (BytesDownloaded / BytesToDownload): работает, даже когда SteamCMD не пишет прогресс в журнал. null — данных нет.</summary>
    public static double? ReadManifestProgress(string manifestPath)
    {
        try
        {
            var t = File.ReadAllText(manifestPath);
            var done = Regex.Match(t, "\"BytesDownloaded\"\\s*\"(\\d+)\""); var total = Regex.Match(t, "\"BytesToDownload\"\\s*\"(\\d+)\"");
            if (!done.Success || !total.Success || !long.TryParse(done.Groups[1].Value, out var d) || !long.TryParse(total.Groups[1].Value, out var tot) || tot <= 0) return null;
            return Math.Clamp(d * 100.0 / tot, 0, 100);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Номер сборки установленного сервера из appmanifest (для показа в интерфейсе).</summary>
    public static string? ReadBuildId(string manifestPath)
    {
        try { var m = Regex.Match(File.ReadAllText(manifestPath), "\"buildid\"\\s*\"(\\d+)\""); return m.Success ? m.Groups[1].Value : null; }
        catch (IOException) { return null; }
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

    private static bool HostAllowed(string host) => AllowedHostSuffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    // ---------------- скачивание steamcmd.zip ----------------

    private HttpClient CreateClient(bool compat) => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        // «совместимый» режим: только TLS 1.2 (обходит сбои рукопожатия TLS 1.3 у некоторых антивирусов и прокси)
        SslOptions = compat ? new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 } : new SslClientAuthenticationOptions()
    }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Способ из рабочего комплекта: Windows PowerShell Invoke-WebRequest. Использует системные настройки TLS, прокси и хранилище сертификатов Windows,
    /// поэтому работает там, где HttpClient получает «The SSL connection could not be established».
    /// </summary>
    private async Task DownloadViaPowerShellAsync(string url, CancellationToken ct)
    {
        var script = "$ProgressPreference='SilentlyContinue'; $ErrorActionPreference='Stop'; " +
                     "try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch {}; " +
                     $"Invoke-WebRequest -UseBasicParsing -Uri '{url}' -OutFile '{PartFile.Replace("'", "''")}'";
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("Не удалось запустить PowerShell.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromMinutes(3));
        using var reg = cts.Token.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch (Exception) { } });
        var err = p.StandardError.ReadToEndAsync(); var outp = p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        var errText = await err.ConfigureAwait(false); await outp.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (cts.IsCancellationRequested) throw new IOException("PowerShell не завершил загрузку за 3 минуты.");
        if (p.ExitCode != 0) throw new IOException("PowerShell Invoke-WebRequest: " + CleanPowerShellError(errText));
    }

    private static string CleanPowerShellError(string text)
    {
        var t = Regex.Replace(text ?? "", @"<[^>]+>", " ");                          // PowerShell иногда отдаёт ошибки в виде CLIXML
        t = Regex.Replace(t, @"\s+", " ").Trim().Replace("#< CLIXML", "").Trim();
        return t.Length == 0 ? "ошибка без текста" : t.Length > 400 ? t[..400] + "…" : t;
    }

    /// <summary>Скачивание через HttpClient с докачкой: частичный файл сохраняется, следующая попытка продолжает с того же байта (Range). Проверяются перенаправления и тип ответа.</summary>
    private async Task DownloadWithResumeAsync(string url, bool compat, CancellationToken ct)
    {
        var client = _ownHttp ? CreateClient(compat) : _http;
        try
        {
            var have = PartialBytes;
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "RustCompanion");
            if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromMinutes(3));
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var final = resp.RequestMessage?.RequestUri;
            if (final is not null && (final.Scheme != Uri.UriSchemeHttps || !HostAllowed(final.Host)))
                throw new InvalidDataException($"Загрузка перенаправлена на небезопасный или посторонний адрес: {final.Scheme}://{final.Host}.");
            if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { TryDelete(PartFile); throw new IOException("Сервер отклонил продолжение загрузки; частичный файл удалён, следующая попытка начнёт заново."); }
            resp.EnsureSuccessStatusCode();
            var media = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (media.Contains("html", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Вместо архива пришла веб-страница (HTML): вероятно, провайдер, прокси или антивирус перехватывает запрос.");
            var append = have > 0 && resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange?.From == have;
            var expected = resp.Content.Headers.ContentLength;
            await using (var src = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            await using (var dst = new FileStream(PartFile, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                long copied = 0; var buf = new byte[81920]; int n;
                while ((n = await src.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0) { await dst.WriteAsync(buf.AsMemory(0, n), cts.Token).ConfigureAwait(false); copied += n; }
                if (expected is { } e && copied != e) throw new IOException($"Загрузка оборвалась: получено {copied} из {e} байт (скачанная часть сохранена и будет докачана).");
            }
        }
        finally { if (_ownHttp) client.Dispose(); }
    }

    private static void ValidateZip(string zipPath)
    {
        using var z = ZipFile.OpenRead(zipPath);                                          // повреждённый или обрезанный архив → InvalidDataException
        if (!z.Entries.Any(e => e.Name.Equals("steamcmd.exe", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("В архиве нет steamcmd.exe.");
    }

    /// <summary>steamcmd.exe — настоящая программа Windows: заголовок «MZ» и разумный размер.</summary>
    private void ValidateSteamCmdExe()
    {
        var exe = _paths.SteamCmdExe;
        var ok = false;
        try
        {
            using var fs = File.OpenRead(exe);
            ok = fs.Length >= MinSteamCmdExeBytes && fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch (IOException) { }
        if (!ok) { TryDelete(exe); throw new InvalidDataException("steamcmd.exe повреждён или это не программа Windows (проверьте файл или скачайте его заново)."); }
    }

    /// <summary>Распаковывает steamcmd.zip в папку SteamCmd (с защитой от выхода за её пределы) и проверяет steamcmd.exe.</summary>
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
        ValidateSteamCmdExe();
    }

    /// <summary>Ручная установка SteamCMD: пользователь указывает скачанный steamcmd.zip или steamcmd.exe.</summary>
    public void ImportSteamCmd(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Файл не найден.", path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".zip") { ExtractSteamCmdZip(path); return; }
        if (ext == ".exe" && Path.GetFileName(path).Equals("steamcmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(_paths.SteamCmd); File.Copy(path, _paths.SteamCmdExe, true); ValidateSteamCmdExe(); return;
        }
        throw new InvalidDataException("Нужен файл steamcmd.zip или steamcmd.exe.");
    }

    /// <summary>
    /// Скачивает steamcmd.exe, если его ещё нет. Порядок: PowerShell Invoke-WebRequest (как в рабочем комплекте), затем HttpClient по официальным зеркалам (обычный TLS и TLS 1.2) с докачкой.
    /// При отмене и сбое частичный steamcmd.zip.part НЕ удаляется — следующая попытка докачивает; удаляется он только после успешной распаковки или если архив оказался повреждённым.
    /// </summary>
    public async Task EnsureSteamCmdAsync(IProgress<SteamCmdProgress>? progress, CancellationToken ct)
    {
        if (File.Exists(_paths.SteamCmdExe)) return;
        Directory.CreateDirectory(_paths.SteamCmd);
        if (File.Exists(PartFile))                                                      // ранее скачанный целиком, но не распакованный архив
        {
            try { ValidateZip(PartFile); ExtractSteamCmdZip(PartFile); TryDelete(PartFile); return; }
            catch (InvalidDataException) { /* обрезан или повреждён: докачаем ниже, а если не получится — начнём заново */ }
        }
        var failures = new List<string>(); var attempts = 0;
        async Task<bool> Try(string label, Func<Task> download)
        {
            ct.ThrowIfCancellationRequested();
            if (attempts++ > 0) await Task.Delay(_retryDelay, ct).ConfigureAwait(false);
            progress?.Report(new SteamCmdProgress("Загрузка SteamCMD", null, "Скачиваю SteamCMD: " + label + "…"));
            try { await download().ConfigureAwait(false); ValidateZip(PartFile); ExtractSteamCmdZip(PartFile); TryDelete(PartFile); return true; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }                            // частичный файл сохраняется
            catch (InvalidDataException ex) { TryDelete(PartFile); failures.Add(label + ": " + Describe(ex)); return false; }   // повреждён — начнём заново
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or AuthenticationException or Win32Exception)
            { failures.Add(label + ": " + Describe(ex)); return false; }                                              // частичный файл сохраняется
        }
        for (var i = 0; i < SteamCmdUrls.Length; i++)
        {
            var url = SteamCmdUrls[i]; var host = new Uri(url).Host;
            if (_ownHttp && OperatingSystem.IsWindows() && i < 2 && await Try("PowerShell, " + host, () => DownloadViaPowerShellAsync(url, ct))) return;
            if (await Try(host, () => DownloadWithResumeAsync(url, false, ct))) return;
            if (_ownHttp && await Try(host + " (TLS 1.2)", () => DownloadWithResumeAsync(url, true, ct))) return;
        }
        throw new IOException(BuildFailureMessage(failures));
    }

    // ---------------- запуск SteamCMD ----------------

    private sealed record RunResult(int Code, bool Success, string? Error, IReadOnlyList<string> Tail, bool TimedOut);

    private bool AnyOurSteamCmdRunning() => OurSteamCmdProcesses().Any();

    private IEnumerable<Process> OurSteamCmdProcesses()
    {
        var mine = Path.GetFullPath(_paths.SteamCmdExe);
        foreach (var p in Process.GetProcessesByName("steamcmd"))
        {
            string? path = null;
            try { path = p.MainModule?.FileName; } catch (Exception) { }
            if (path is not null && string.Equals(Path.GetFullPath(path), mine, StringComparison.OrdinalIgnoreCase)) yield return p;
        }
    }

    private void KillOurSteamCmd() { foreach (var p in OurSteamCmdProcesses()) { try { p.Kill(true); } catch (Exception) { } } }

    /// <summary>При первом запуске SteamCMD обновляет сам себя и перезапускается; дочерний процесс может ещё работать, когда исходный уже завершился. Ждём, пока все копии закончат.</summary>
    private async Task WaitForSteamCmdIdleAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMinutes(20);
        while (DateTime.UtcNow < deadline && AnyOurSteamCmdRunning()) { ct.ThrowIfCancellationRequested(); await Task.Delay(500, ct).ConfigureAwait(false); }
    }

    /// <summary>
    /// Запускает steamcmd.exe как в рабочем комплекте — обычным процессом без перехвата вывода (при перенаправлении SteamCMD буферизует и обрезает вывод, это известная особенность).
    /// Прогресс и ошибки читаются из его собственных журналов logs\console_log.txt и logs\stderr.txt, а процент — ещё и из манифеста Steam.
    /// </summary>
    private async Task<RunResult> RunSteamCmdAsync(string args, IProgress<SteamCmdProgress>? progress, CancellationToken ct, TimeSpan timeout)
    {
        Directory.CreateDirectory(LogsDir);
        var consoleLog = new LogTail(Path.Combine(LogsDir, "console_log.txt"), fromEnd: true);
        var stderrLog = new LogTail(Path.Combine(LogsDir, "stderr.txt"), fromEnd: true);
        var psi = new ProcessStartInfo(_paths.SteamCmdExe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _paths.SteamCmd };
        using var p = Process.Start(psi) ?? throw new IOException("Не удалось запустить SteamCMD.");
        using var tcts = CancellationTokenSource.CreateLinkedTokenSource(ct); tcts.CancelAfter(timeout);
        using var reg = tcts.Token.Register(KillOurSteamCmd);

        var success = false; string? error = null; var tail = new Queue<string>(); var lastPercentAt = DateTime.UtcNow; var lastManifestCheck = DateTime.MinValue; string lastLine = "";
        void Handle(string raw, bool fromStderr)
        {
            var line = StripLogTimestamp(raw).Trim(); if (line.Length == 0 || line == lastLine) return; lastLine = line;
            var pr = ParseLine(line); if (pr is null) return;
            if (fromStderr && pr.Phase == "") pr = new SteamCmdProgress("", null, "[stderr] " + line);
            if (pr.Phase == "Готово") success = true;
            if (pr.Phase == "Ошибка") error = pr.Line;
            if (pr.Percent is not null) lastPercentAt = DateTime.UtcNow; else { tail.Enqueue(pr.Line); if (tail.Count > 15) tail.Dequeue(); }
            progress?.Report(pr);
        }
        void PollOnce()
        {
            foreach (var l in consoleLog.ReadNew()) Handle(l, false);
            foreach (var l in stderrLog.ReadNew()) Handle(l, true);
            if (DateTime.UtcNow - lastPercentAt > TimeSpan.FromSeconds(8) && DateTime.UtcNow - lastManifestCheck > TimeSpan.FromSeconds(2))
            {
                lastManifestCheck = DateTime.UtcNow;
                if (SteamCmdService.ReadManifestProgress(_paths.Manifest) is { } pct && pct > 0) { lastPercentAt = DateTime.UtcNow; progress?.Report(new SteamCmdProgress("Загрузка", pct, $"Загрузка: {pct:0.0}%")); }
            }
        }
        using var pollStop = new CancellationTokenSource();
        var poller = Task.Run(async () => { try { while (!pollStop.IsCancellationRequested) { PollOnce(); await Task.Delay(700, pollStop.Token).ConfigureAwait(false); } } catch (OperationCanceledException) { } });

        await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        var code = p.ExitCode;
        try { await WaitForSteamCmdIdleAsync(tcts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
        pollStop.Cancel(); await poller.ConfigureAwait(false);
        PollOnce();                                                                      // дочитываем хвост журнала
        ct.ThrowIfCancellationRequested();
        var timedOut = tcts.IsCancellationRequested;
        if (error is null && !success && code == 0 && _paths.IsInstalled) success = true;
        return new RunResult(code, success, error, tail.ToList(), timedOut);
    }

    /// <summary>Первый запуск SteamCMD (+quit): он скачивает собственные компоненты. Выполняется отдельно и один раз, пока не появятся его файлы (до трёх запусков).</summary>
    public async Task BootstrapAsync(IProgress<SteamCmdProgress>? progress, CancellationToken ct)
    {
        if (IsSteamCmdInitialized) return;
        progress?.Report(new SteamCmdProgress("Первичное обновление SteamCMD", null, "Первый запуск SteamCMD: он скачивает собственные компоненты (один раз, до нескольких минут)…"));
        for (var i = 0; i < 3 && !IsSteamCmdInitialized; i++)
        {
            var r = await RunSteamCmdAsync("+quit", progress, ct, TimeSpan.FromMinutes(15)).ConfigureAwait(false);
            progress?.Report(new SteamCmdProgress("Первичное обновление SteamCMD", null, $"Запуск {i + 1}: код {r.Code}" + (IsSteamCmdInitialized ? ", компоненты установлены." : ".")));
        }
        if (!IsSteamCmdInitialized) progress?.Report(new SteamCmdProgress("Первичное обновление SteamCMD", null, "SteamCMD не создал свои файлы после первого запуска; продолжаю — установка попробует ещё раз."));
    }

    /// <summary>Устанавливает или обновляет сервер (validate=true — ещё и проверка файлов). Не качает заново то, что уже есть и актуально.</summary>
    public async Task<SteamCmdResult> InstallOrUpdateAsync(bool validate, IProgress<SteamCmdProgress>? progress, CancellationToken ct)
    {
        var phase = "prepare";
        try
        {
            _paths.EnsureFolders(); Directory.CreateDirectory(_paths.DedicatedServer);
            var space = CheckFreeSpace(_paths.DedicatedServer, _paths.IsInstalled ? MinFreeForUpdate : MinFreeForInstall);
            if (space is not null) return new(SteamCmdOutcome.Failed, space);
            phase = "steamcmd"; await EnsureSteamCmdAsync(progress, ct).ConfigureAwait(false);
            phase = "bootstrap"; await BootstrapAsync(progress, ct).ConfigureAwait(false);
            phase = "server";
            RunResult? last = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) progress?.Report(new SteamCmdProgress("Повтор", null, $"SteamCMD завершился (код {last!.Code}) без результата, повторяю запуск {attempt + 1}/3…"));
                last = await RunSteamCmdAsync(BuildArguments(_paths.DedicatedServer, validate), progress, ct, TimeSpan.FromHours(8)).ConfigureAwait(false);
                if (last.Success || (last.Code == 0 && _paths.IsInstalled)) return new(SteamCmdOutcome.Success, "Rust Dedicated Server установлен и актуален.");
                if (last.Error is not null || last.TimedOut) break;                     // реальная ошибка Steam или зависание — повтор не поможет
            }
            return new(SteamCmdOutcome.Failed, BuildInstallFailure(last!));
        }
        catch (OperationCanceledException)
        {
            KillOurSteamCmd();
            return new(SteamCmdOutcome.Cancelled, phase switch
            {
                "steamcmd" => $"Загрузка SteamCMD отменена. Скачанная часть ({PartialBytes / 1024} КБ) сохранена и будет докачана при следующем запуске.",
                "bootstrap" => "Первичное обновление SteamCMD прервано. При следующем запуске оно продолжится.",
                _ => "Загрузка отменена. Скачанная часть сохранена, следующая загрузка продолжится с этого места."
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        { return new(SteamCmdOutcome.Failed, "Ошибка загрузки: " + Describe(ex)); }
    }

    private string BuildInstallFailure(RunResult r)
    {
        var sb = new StringBuilder();
        sb.Append(r.TimedOut ? "SteamCMD не завершился за отведённое время и был остановлен." : r.Error is not null ? "SteamCMD: " + ExplainError(r.Error) + "." : $"SteamCMD завершился с кодом {r.Code}, но сервер не установлен.");
        if (r.Tail.Count > 0) sb.Append(" Последние строки: ").Append(string.Join(" | ", r.Tail.TakeLast(4)));
        var hints = CollectLogHints(); if (hints.Count > 0) sb.Append(" Из журналов SteamCMD: ").Append(string.Join(" | ", hints));
        if (_paths.HasPartialInstall) sb.Append(" Установка прервана — повторное нажатие «Скачать сервер» продолжит загрузку.");
        if (NonAsciiPath(_paths.DedicatedServer) || NonAsciiPath(_paths.SteamCmd)) sb.Append(" Внимание: в пути установки есть не-ASCII символы (" + _paths.Root + ") — SteamCMD и игры Unity иногда плохо с ними работают.");
        sb.Append(" Журналы: ").Append(LogsDir);
        return sb.ToString();
    }

    private static bool NonAsciiPath(string p) => p.Any(c => c > 127);

    private List<string> CollectLogHints()
    {
        var res = new List<string>();
        foreach (var name in new[] { "stderr.txt", "console_log.txt", "content_log.txt" })
        {
            try
            {
                var f = Path.Combine(LogsDir, name); if (!File.Exists(f)) continue;
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var sr = new StreamReader(fs, Encoding.UTF8);
                var q = new Queue<string>(); string? l; while ((l = sr.ReadLine()) is not null) { if (Regex.IsMatch(l, @"error|fail|denied|disk|space|timeout|no connection|0x[0-9a-f]{3}", RegexOptions.IgnoreCase)) { q.Enqueue(StripLogTimestamp(l).Trim()); if (q.Count > 3) q.Dequeue(); } }
                res.AddRange(q);
            }
            catch (IOException) { }
        }
        return res.Distinct().TakeLast(5).ToList();
    }

    private static void TryDelete(string file) { try { if (File.Exists(file)) File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
}
