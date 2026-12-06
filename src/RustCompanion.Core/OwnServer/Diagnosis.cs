using System.ComponentModel;
using System.Text.RegularExpressions;

namespace RustCompanion.Core.OwnServer;

/// <summary>Понятное объяснение, почему RustDedicated.exe не запустился или аварийно завершился: по коду выхода Windows и по последним строкам журнала сервера.</summary>
public static class StartupDiagnosis
{
    private static readonly (Regex Rx, string Text)[] LogRules =
    {
        (new(@"address already in use|only one usage of each socket address|failed to bind|could not (?:bind|listen)|port \d+ (?:is )?(?:already )?in use", RegexOptions.IgnoreCase | RegexOptions.Compiled), "порт уже занят другой программой — измените игровой порт или закройте программу, которая его использует"),
        (new(@"out of memory|not enough memory|insufficient memory|outofmemory|cannot allocate", RegexOptions.IgnoreCase | RegexOptions.Compiled), "не хватает оперативной памяти для запуска мира — закройте другие программы или уменьшите размер карты"),
        (new(@"levelurl|map file|failed to (?:download|load) (?:the )?(?:map|level)|invalid map|corrupt(?:ed)? map|could not (?:read|open) .*\.map", RegexOptions.IgnoreCase | RegexOptions.Compiled), "сервер не смог получить или прочитать карту — проверьте файл карты (выберите его заново) и путь к папке Maps"),
        (new(@"access to the path .* is denied|unauthorizedaccess|permission denied|access is denied", RegexOptions.IgnoreCase | RegexOptions.Compiled), "нет прав доступа к файлу или папке — переместите программу в папку без ограничений или запустите её с нужными правами"),
        (new(@"steamworks|steamapi_init|steam (?:server )?(?:init|initiali[sz]ation) fail|failed to init(?:ialize)? steam", RegexOptions.IgnoreCase | RegexOptions.Compiled), "в журнале ошибка инициализации Steam — проверьте подключение к интернету и работу Steam"),
        (new(@"easyanticheat|\beac\b.*(?:fail|error|unable)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ошибка EasyAntiCheat — проверьте файлы сервера («Проверить файлы») и антивирус"),
        (new(@"could not load file or assembly|dllnotfound|failed to load library|unable to load dll|missing .*\.dll", RegexOptions.IgnoreCase | RegexOptions.Compiled), "не удалось загрузить библиотеку — выполните «Проверить файлы» и установите Microsoft Visual C++ Redistributable 2015–2022 (x64)"),
        (new(@"crash!!!|fatal error|unhandled exception|segmentation fault|stack overflow", RegexOptions.IgnoreCase | RegexOptions.Compiled), "сервер аварийно завершился (сбой Unity/игры) — смотрите последние строки журнала ниже"),
    };

    /// <summary>Объяснение кода завершения процесса (NTSTATUS Windows); null — код ничего не говорит.</summary>
    public static string? DescribeExitCode(int code) => unchecked((uint)code) switch
    {
        0xC0000135 => "не найдена системная библиотека (чаще всего Microsoft Visual C++ Redistributable 2015–2022 x64) — установите её",
        0xC0000142 => "не удалось инициализировать библиотеку при запуске — перезагрузите компьютер и выполните «Проверить файлы»",
        0xC000007B => "файл сервера повреждён или не подходит для 64-разрядной Windows — выполните «Проверить файлы»",
        0xC0000005 => "нарушение доступа к памяти (0xC0000005): сервер аварийно завершился — возможно, мешает антивирус или повреждены файлы",
        0xC0000374 => "повреждение памяти (0xC0000374): сервер аварийно завершился",
        0xC0000409 => "сервер аварийно завершился (переполнение стека, 0xC0000409)",
        0xC0000017 => "не хватает памяти (0xC0000017)",
        _ => null
    };

    /// <summary>Итоговое сообщение: код выхода, причина по коду и по журналу, последние строки журнала.</summary>
    public static string Analyze(int? exitCode, IReadOnlyList<string> logLines, OwnServerSettings s)
    {
        var causes = new List<string>();
        if (exitCode is { } code && DescribeExitCode(code) is { } byCode) causes.Add(byCode);
        foreach (var line in logLines)
            foreach (var (rx, text) in LogRules)
                if (rx.IsMatch(line) && !causes.Contains(text)) causes.Add(text);
        var head = exitCode is { } c ? $"Сервер завершился (код {c}{(c < 0 ? $", 0x{unchecked((uint)c):X8}" : "")})." : "Сервер завершился неожиданно.";
        var sb = new System.Text.StringBuilder(head);
        if (causes.Count > 0) sb.Append(" Вероятная причина: ").Append(string.Join("; ", causes.Take(2))).Append('.');
        var tail = logLines.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(3).Select(l => l.Trim()).ToList();
        if (tail.Count > 0) sb.Append(" Последние строки журнала: ").Append(string.Join(" | ", tail.Select(l => l.Length > 160 ? l[..160] + "…" : l)));
        else sb.Append(" Журнал пуст: сервер завершился до того, как начал его писать");
        if (tail.Count == 0 && causes.Count == 0) sb.Append(" (чаще всего это отсутствие Visual C++ Redistributable, антивирус или повреждённые файлы — выполните «Проверить файлы»)");
        if (tail.Count == 0) sb.Append('.');
        return sb.ToString();
    }

    /// <summary>Понятная причина отказа Windows запустить процесс (Win32Exception).</summary>
    public static string DescribeStartError(Win32Exception ex) => ex.NativeErrorCode switch
    {
        2 or 3 => "RustDedicated.exe не найден — выполните «Проверить файлы» или скачайте сервер заново.",
        5 => "Windows отказала в доступе к RustDedicated.exe: проверьте антивирус, SmartScreen и права на папку сервера.",
        193 => "RustDedicated.exe не является корректным приложением Windows (повреждён или не x64) — выполните «Проверить файлы».",
        225 or 226 => "Антивирус заблокировал или удалил RustDedicated.exe — добавьте папку сервера в исключения и выполните «Проверить файлы».",
        740 => "Для запуска RustDedicated.exe требуются права администратора.",
        1260 => "Запуск RustDedicated.exe запрещён политикой безопасности (AppLocker, SmartScreen или аналогичной).",
        _ => $"Windows не смогла запустить RustDedicated.exe: {ex.Message} (код {ex.NativeErrorCode})."
    };
}

/// <summary>Проверка перед запуском: файлы сервера на месте, папка доступна для записи, на диске есть место под мир.</summary>
public static class StartupPreflight
{
    public const long MinFreeBytes = 1L * 1024 * 1024 * 1024;

    /// <summary>Текст проблемы или null, если можно запускать.</summary>
    public static string? Check(OwnServerPaths paths)
    {
        if (!File.Exists(paths.RustExe)) return "RustDedicated.exe не найден. Нажмите «Скачать сервер».";
        if (paths.HasPartialInstall) return "Установка сервера не завершена (была прервана). Нажмите «Скачать сервер» — загрузка продолжится с того места, где остановилась.";
        if (!Directory.Exists(Path.Combine(paths.DedicatedServer, "RustDedicated_Data")) || !File.Exists(Path.Combine(paths.DedicatedServer, "UnityPlayer.dll")))
            return "Файлы сервера неполные или повреждены (нет RustDedicated_Data или UnityPlayer.dll). Нажмите «Проверить файлы».";
        try
        {
            Directory.CreateDirectory(paths.Logs);
            foreach (var dir in new[] { paths.DedicatedServer, paths.Logs })
            {
                var probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N")[..8]);
                File.WriteAllText(probe, "x"); File.Delete(probe);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Нет прав записи в папку сервера или журналов: " + ex.Message; }
        var space = SteamCmdService.CheckFreeSpace(paths.DedicatedServer, MinFreeBytes);
        return space is null ? null : space + " Для мира и сохранений нужно свободное место.";
    }
}
