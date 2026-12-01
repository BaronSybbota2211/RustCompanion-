using System.Diagnostics;
using RustCompanion.Updates;

namespace RustCompanion.Updater;

/// <summary>
/// Updater.exe: проверяет последний релиз в GitHub Releases (https://github.com/BaronSybbota2211/RustCompanion-), скачивает архив, проверяет SHA-256,
/// распаковывает во временную папку внутри папки программы, закрывает Rust Companion, ставит файлы с откатом при любой ошибке и запускает программу.
/// Данные пользователя (база, настройки, ключи) лежат в %LOCALAPPDATA%\RustCompanion и обновлением не затрагиваются.
/// Параметры: --check (только проверить, код 10 = есть обновление), --force (переустановить текущую версию), --no-launch (не запускать программу),
/// --require-checksum (останавливаться, если у релиза нет SHA-256; по умолчанию без суммы обновление ставится с предупреждением, если архив прошёл остальные проверки).
/// Перед заменой файлов Updater сам закрывает все запущенные копии Rust Companion (мягко, по сигналу выхода, затем принудительно), после обновления запускает новую версию и перенаправляет ярлыки на неё.
/// Коды выхода: 0 — готово или обновлений нет; 1 — отмена/непредвиденная ошибка; 2 — нет сети; 3 — релиз/скачивание/проверка; 4 — не удалось обновить файлы (старая версия цела); 5 — программа не закрыта; 10 — обновление доступно (--check).
/// </summary>
internal static class Program
{
    private static readonly string InstallDir = Path.GetFullPath(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
    private static string[] _args = Array.Empty<string>();
    private static bool _interactive;

    private static bool Has(string flag) => _args.Contains(flag, StringComparer.OrdinalIgnoreCase);

    private static async Task<int> Main(string[] args)
    {
        _args = args;
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch (Exception) { }
        _interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected;
        try { Console.Title = "Rust Companion — обновление"; } catch (Exception) { }
        using var mutex = new Mutex(true, @"Local\RustCompanion.Updater", out var first);
        if (!first) { Say("Updater уже запущен."); return 0; }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try { return await RunAsync(cts.Token); }
        catch (OperationCanceledException) { return Finish(1, "Отменено.", false); }
        catch (Exception ex) { return Finish(1, "Непредвиденная ошибка: " + ex.Message, true); }
    }

    private static async Task<int> RunAsync(CancellationToken ct)
    {
        InstallApplier.CleanupLeftovers(InstallDir);
        var exe = Path.Combine(InstallDir, InstalledVersion.MainExe);
        var current = InstalledVersion.Read(exe);
        var cur = current is null ? new Version(0, 0, 0, 0) : GitHubReleases.Normalize(current);
        Say("Rust Companion — обновление");
        Say("Папка программы: " + InstallDir);
        Say("Установленная версия: " + (current is null ? "не найдена" : cur.ToString(3)));
        Say("Проверяю наличие обновлений на GitHub…");

        using var client = new UpdateClient();
        var latest = await client.GetLatestAsync(ct);
        switch (latest.Kind)
        {
            case LatestKind.NetworkError: return Finish(2, latest.Message + " Проверьте подключение к интернету.", true);
            case LatestKind.NoReleases: return Finish(0, latest.Message + " Обновлять нечего.", true, pause: true);
            case LatestKind.Ok: break;
            default: return Finish(3, latest.Message, true);
        }
        var info = latest.Info!;
        if (info.Version <= cur && !Has("--force")) return Finish(0, $"Установлена последняя версия ({cur.ToString(3)}). Обновление не требуется.", true, pause: true);
        Say($"Доступна версия {info.Version.ToString(3)} (релиз {info.Tag}).");
        if (!string.IsNullOrWhiteSpace(info.Notes)) Say("Что нового: " + info.Notes!.Replace("\r", "").Split('\n').First(l => l.Trim().Length > 0).Trim());
        if (Has("--check")) return Finish(10, "Обновление доступно. Запустите Updater.exe без параметров, чтобы установить.", false);

        string work;
        try
        {
            work = Path.Combine(InstallDir, InstallApplier.StagingFolder, Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(work);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return Finish(4, $"Невозможно обновить файлы: нет доступа на запись в «{InstallDir}». Установите программу в папку пользователя (setup.cmd) или запустите Updater от имени администратора.", true);
        }
        try
        {
            var zip = Path.Combine(work, "package.zip");
            Say($"Скачиваю {info.Package.Name}…");
            var dl = await DownloadWithRetryAsync(client, info.Package, zip, ct);
            if (dl is not null) return Finish(dl.Value.Code, dl.Value.Message, true);

            Say("Проверяю контрольную сумму SHA-256…");
            var expected = info.Package.Sha256;
            if (expected is null && info.ChecksumFile is not null)
            {
                try { expected = GitHubReleases.FindChecksum(await client.DownloadTextAsync(info.ChecksumFile, ct), info.Package.Name); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException) { return Finish(3, "Не удалось получить файл контрольных сумм: " + ex.Message, true); }
            }
            if (expected is null && Has("--require-checksum")) return Finish(3, "В релизе нет контрольной суммы SHA-256 для архива, а указан параметр --require-checksum. Обновление остановлено.", true);
            if (expected is null) Say("Внимание: у релиза нет контрольной суммы SHA-256. Архив взят из официального релиза по HTTPS и проверяется на целостность и версию.");
            if (expected is not null)
            {
                var actual = await FileHash.Sha256Async(zip, ct);
                if (!FileHash.Equal(actual, expected)) return Finish(3, "Контрольная сумма не совпала: файл повреждён при загрузке или подменён. Обновление отменено, установленная версия не тронута.", true);
                Say("Контрольная сумма совпала.");
            }

            Say("Распаковываю…");
            var staged = Path.Combine(work, "files");
            IReadOnlyList<string> files;
            try { files = SafeZip.Extract(zip, staged); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { return Finish(3, "Архив обновления непригоден: " + ex.Message, true); }
            var stagedExe = Path.Combine(staged, InstalledVersion.MainExe);
            if (!File.Exists(stagedExe)) return Finish(3, "В архиве нет RustCompanion.exe, обновление отменено.", true);
            var stagedVersion = InstalledVersion.Read(stagedExe);
            if (stagedVersion is not null && GitHubReleases.Normalize(stagedVersion) != info.Version)
                return Finish(3, $"Версия программы в архиве ({GitHubReleases.Normalize(stagedVersion).ToString(3)}) не совпадает с версией релиза ({info.Version.ToString(3)}). Обновление отменено.", true);

            if (!CloseRunningApps()) return Finish(5, "Не удалось закрыть запущенный Rust Companion. Закройте его вручную (в трее — «Выход» в меню значка) и запустите Updater снова.", true);

            Say("Устанавливаю файлы…");
            var applied = InstallApplier.Apply(staged, InstallDir, files);
            if (!applied.Ok) return Finish(4, "Обновить файлы не удалось: " + applied.Error, true);
            if (!File.Exists(exe)) return Finish(4, "После обновления не найден RustCompanion.exe.", true);

            var shortcuts = OperatingSystem.IsWindows() ? ShortcutRefresher.Refresh(exe) : 0;
            var done = $"Готово: Rust Companion обновлён до версии {info.Version.ToString(3)} (файлов обновлено: {applied.Replaced}, ярлыков перенаправлено на новую версию: {shortcuts}).";
            return Finish(0, done, true, pause: true);
        }
        finally { try { Directory.Delete(Path.Combine(InstallDir, InstallApplier.StagingFolder), true); } catch (Exception) { } }
    }

    private static async Task<(int Code, string Message)?> DownloadWithRetryAsync(UpdateClient client, ReleaseAsset asset, string dest, CancellationToken ct)
    {
        var lastPct = -1;
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            if (p.Total <= 0) return;
            var pct = (int)(p.Done * 100 / p.Total);
            if (pct == lastPct) return;
            lastPct = pct; Console.Write($"\r  {pct,3}%  ({p.Done / 1048576.0:0.0} из {p.Total / 1048576.0:0.0} МБ)   ");
        });
        var delays = new[] { 2, 5 };
        for (var attempt = 0; ; attempt++)
        {
            try { await client.DownloadAsync(asset, dest, progress, ct); Console.WriteLine(); return null; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                Console.WriteLine();
                if (attempt >= delays.Length) return (2, "Не удалось скачать обновление: " + ex.Message);
                Say($"Ошибка загрузки ({ex.Message}). Повтор через {delays[attempt]} с…");
                await Task.Delay(TimeSpan.FromSeconds(delays[attempt]), ct);
            }
            catch (InvalidOperationException ex) { Console.WriteLine(); return (3, "Загрузка отклонена: " + ex.Message); }
        }
    }

    /// <summary>PID фонового хоста карты собственного сервера: это тоже RustCompanion.exe, но его закрывать не нужно (он раздаёт карту работающему серверу).</summary>
    private static int? MapHostPid()
    {
        try
        {
            var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RustCompanion", "Server", "Config", "maphost.pid");
            return File.Exists(f) && int.TryParse(File.ReadAllText(f).Trim(), out var pid) ? pid : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>Все запущенные копии Rust Companion (в любых папках), кроме самого Updater и хоста карты.</summary>
    private static List<Process> FindRunningApps()
    {
        var host = MapHostPid(); var self = Environment.ProcessId;
        return Process.GetProcessesByName("RustCompanion").Where(p => p.Id != self && p.Id != host).ToList();
    }

    /// <summary>
    /// Закрывает все копии автоматически: сначала сигнал выхода (программа выходит штатно, даже из трея), затем закрытие окна, и только если за 25 секунд
    /// копия не завершилась — принудительное завершение процесса (без дочерних, чтобы не остановить работающий собственный сервер Rust).
    /// </summary>
    private static bool CloseRunningApps()
    {
        var apps = FindRunningApps();
        if (apps.Count == 0) return true;
        Say($"Закрываю запущенный Rust Companion (копий: {apps.Count})…");
        UpdateSignal.Request();
        foreach (var p in apps) { try { p.CloseMainWindow(); } catch (Exception) { } }
        var until = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < until) { if (FindRunningApps().Count == 0) return true; Thread.Sleep(300); }
        foreach (var p in FindRunningApps())
        {
            Say($"Копия (PID {p.Id}) не закрылась сама — завершаю принудительно.");
            try { p.Kill(false); } catch (Exception) { }
        }
        var end = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < end) { if (FindRunningApps().Count == 0) return true; Thread.Sleep(300); }
        return FindRunningApps().Count == 0;
    }

    private static void Say(string text) => Console.WriteLine(text);

    /// <summary>Печатает итог, при необходимости ждёт нажатия клавиши (чтобы окно не исчезло с ошибкой) и запускает программу.</summary>
    private static int Finish(int code, string message, bool launchApp, bool pause = false)
    {
        Say(message);
        if (_interactive && (code != 0 || pause))
        {
            if (code != 0) { Say("Нажмите любую клавишу…"); try { Console.ReadKey(true); } catch (Exception) { } }
            else Thread.Sleep(1500);
        }
        var exe = Path.Combine(InstallDir, InstalledVersion.MainExe);
        if (launchApp && !Has("--no-launch") && !Has("--check") && File.Exists(exe))
        {
            try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = InstallDir }); Say("Запускаю Rust Companion…"); }
            catch (Exception ex) { Say("Не удалось запустить программу: " + ex.Message); }
        }
        return code;
    }
}
