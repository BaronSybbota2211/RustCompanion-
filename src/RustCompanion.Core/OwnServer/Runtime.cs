using System.ComponentModel;
using System.Diagnostics;

namespace RustCompanion.Core.OwnServer;

public enum ServerState { NotInstalled, Stopped, Starting, Running, Stopping, Error }

public sealed record ServerStatus(ServerState State, int Players, int MaxPlayers, string? Detail, int? Pid)
{
    public static ServerStatus Of(ServerState s, int max = 0, string? detail = null, int? pid = null, int players = 0) => new(s, players, max, detail, pid);
}

/// <summary>
/// Запуск и остановка RustDedicated.exe отдельным процессом. Параметры запуска и способ подключения карты (server.levelurl = file:///…) взяты из рабочего комплекта START_SERVER.bat.
/// Сервер пишет журнал сам (-logfile) и не связан с окном RustCompanion: после закрытия программы он продолжает работать, а при следующем запуске программа находит его по сохранённому
/// PID и времени старта (Attach). Если сервер упал при запуске, причина определяется по коду завершения и журналу (StartupDiagnosis).
/// </summary>
public sealed class OwnServerRuntime : IDisposable
{
    private readonly OwnServerPaths _paths; private readonly OwnServerConfigStore _config; private readonly AdminRosterStore _roster; private readonly MapLibrary _maps;
    private readonly Func<ProcessStartInfo, Process?> _starter; private readonly TimeSpan _earlyExitWindow; private readonly TimeSpan _portWait;
    private readonly object _gate = new(); private CancellationTokenSource? _monitorCts; private LogTail? _tail;
    private bool _stopRequested;

    public ServerStatus Status { get; private set; }
    public event Action<ServerStatus>? StatusChanged;
    public event Action<string>? Message;                     // сообщения RustCompanion (ход запуска, ошибки)
    public event Action<IReadOnlyList<LogLine>>? LogLines;    // новые строки журнала сервера

    /// <param name="starter">Для тестов: подмена запуска процесса (по умолчанию Process.Start).</param>
    public OwnServerRuntime(OwnServerPaths paths, OwnServerConfigStore config, AdminRosterStore roster, MapLibrary maps,
        Func<ProcessStartInfo, Process?>? starter = null, TimeSpan? earlyExitWindow = null, TimeSpan? portWait = null)
    {
        _paths = paths; _config = config; _roster = roster; _maps = maps;
        _starter = starter ?? Process.Start; _earlyExitWindow = earlyExitWindow ?? TimeSpan.FromSeconds(5); _portWait = portWait ?? TimeSpan.FromSeconds(8);
        Status = ServerStatus.Of(paths.IsInstalled ? ServerState.Stopped : ServerState.NotInstalled);
    }

    public bool IsBusyOrRunning => Status.State is ServerState.Starting or ServerState.Running or ServerState.Stopping;

    private void Say(string text) { LogArchive.AppendCompanion(_paths, text); Message?.Invoke(text); }
    private void Set(ServerStatus s) { Status = s; StatusChanged?.Invoke(s); }

    // ---------- PID-файл: «PID время_старта_в_тиках_UTC» (время защищает от повторного использования PID другим процессом) ----------
    private (int Pid, long? StartTicks)? ReadPidInfo()
    {
        try
        {
            if (!File.Exists(_paths.PidFile)) return null;
            var parts = File.ReadAllText(_paths.PidFile).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !int.TryParse(parts[0], out var pid) || pid <= 0) return null;
            return (pid, parts.Length > 1 && long.TryParse(parts[1], out var t) && t > 0 ? t : null);
        }
        catch (IOException) { return null; }
    }

    private static long StartTicksOf(Process p) { try { return p.StartTime.ToUniversalTime().Ticks; } catch (Exception) { return 0; } }

    private bool IsOurServer(int pid, long? startTicks)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited || !p.ProcessName.Equals("RustDedicated", StringComparison.OrdinalIgnoreCase)) return false;
            if (startTicks is > 0)
            {
                try { if (Math.Abs(p.StartTime.ToUniversalTime().Ticks - startTicks.Value) > TimeSpan.FromSeconds(5).Ticks) return false; } catch (Exception) { /* время старта недоступно — довольствуемся именем */ }
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Вызывать при старте программы и после установки/очистки: находит уже работающий сервер или обновляет состояние «установлен / не установлен».</summary>
    public void Attach()
    {
        var s = _config.Load();
        if (ReadPidInfo() is { } info && IsOurServer(info.Pid, info.StartTicks))
        {
            var latest = LogArchive.ListSessions(_paths).FirstOrDefault();
            _tail = latest is null ? null : new LogTail(latest, fromEnd: false);
            Set(ServerStatus.Of(ServerState.Starting, s.MaxPlayers, "Сервер уже запущен, подключаюсь…", info.Pid));
            Say("Найден запущенный сервер (PID " + info.Pid + "), продолжаю наблюдение.");
            StartMonitor(info.Pid, info.StartTicks, null, latest);
        }
        else
        {
            TryDelete(_paths.PidFile);
            if (!IsBusyOrRunning) Set(ServerStatus.Of(_paths.IsInstalled ? ServerState.Stopped : ServerState.NotInstalled, s.MaxPlayers));
        }
    }

    /// <summary>Ждёт освобождения портов (после остановки сокеты закрываются не мгновенно). Возвращает первый занятый порт или null.</summary>
    private async Task<int?> FirstBusyPortAsync(IReadOnlyList<int> ports, CancellationToken ct)
    {
        var until = DateTime.UtcNow + _portWait;
        while (true)
        {
            var busy = ports.Where(p => !ServerLaunchBuilder.IsPortFree(p)).Cast<int?>().FirstOrDefault();
            if (busy is null) return null;
            if (DateTime.UtcNow >= until) return busy;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    public async Task<string?> StartAsync(CancellationToken ct = default)
    {
        lock (_gate) { if (Status.State is ServerState.Starting or ServerState.Running or ServerState.Stopping) return "Сервер уже запущен или выполняет операцию."; }
        var s = _config.Load();
        try
        {
            if (!_paths.IsInstalled)
                return _paths.HasPartialInstall ? "Установка сервера не завершена (была прервана). Нажмите «Скачать сервер» — загрузка продолжится." : "Сервер не установлен: сначала нажмите «Скачать сервер».";
            if (s.Mode != PlayMode.Local) return "Режим «Играть с друзьями» пока недоступен: запускается только локальный сервер.";
            var errors = OwnServerSettingsRules.Validate(s);
            if (errors.Count > 0) return errors[0];
            MapEntry? map = null; string? levelUrl = null;
            if (!string.IsNullOrEmpty(s.ActiveMapId))
            {
                map = _maps.Get(s.ActiveMapId);
                if (map is null || !File.Exists(_maps.FilePath(map))) return "Выбранная карта не найдена в папке Maps. Выберите карту заново.";
                levelUrl = ServerLaunchBuilder.MapFileUrl(_maps.FilePath(map));
            }
            Set(ServerStatus.Of(ServerState.Starting, s.MaxPlayers, "Проверка файлов и портов…"));
            var pre = StartupPreflight.Check(_paths);
            if (pre is not null) { Say("Проверка перед запуском не пройдена: " + pre); Set(ServerStatus.Of(ServerState.Stopped, s.MaxPlayers)); return pre; }
            StopMapHost();                                                           // остаток фонового хоста карты от прежних версий программы (в локальном режиме он не нужен)
            var busy = await FirstBusyPortAsync(new[] { s.Port, s.RconPort }, ct).ConfigureAwait(false);
            if (busy is { } bp) { Set(ServerStatus.Of(ServerState.Stopped, s.MaxPlayers)); return $"Порт {bp} занят другой программой. Измените порт в настройках сервера или закройте программу, которая его использует."; }

            _stopRequested = false;
            _paths.EnsureFolders();
            var usersCfg = UsersCfg.Write(_paths, s.Identity, _roster.Load());
            Say("Список администраторов записан: " + usersCfg);
            var log = LogArchive.NewSessionFile(_paths); LogArchive.Prune(_paths);
            var args = ServerLaunchBuilder.BuildArguments(s, log, levelUrl);
            Say("Рабочая папка: " + _paths.DedicatedServer);
            Say("Команда запуска: RustDedicated.exe " + ServerLaunchBuilder.MaskSecrets(args));
            if (levelUrl is not null) Say($"Карта «{map!.DisplayName}»: server.levelurl = {levelUrl}");
            Say("Журнал сервера: " + log);

            var psi = new ProcessStartInfo(_paths.RustExe, args) { WorkingDirectory = _paths.DedicatedServer, UseShellExecute = false, CreateNoWindow = true };
            Process? p;
            try { p = _starter(psi); }
            catch (Win32Exception ex)
            {
                var msg = StartupDiagnosis.DescribeStartError(ex);
                Set(ServerStatus.Of(ServerState.Error, s.MaxPlayers, msg)); Say("Ошибка запуска: " + msg);
                return msg;
            }
            if (p is null) { Set(ServerStatus.Of(ServerState.Stopped, s.MaxPlayers)); return "Не удалось запустить RustDedicated.exe (Windows не вернула процесс)."; }
            var ticks = StartTicksOf(p);
            File.WriteAllText(_paths.PidFile, $"{p.Id} {ticks}");
            _tail = new LogTail(log);
            Set(ServerStatus.Of(ServerState.Starting, s.MaxPlayers, "Сервер запускается: загрузка и генерация мира может занять несколько минут.", p.Id));

            // мгновенное падение (нет библиотеки, повреждены файлы, антивирус) обнаруживаем сразу и объясняем причину, а не оставляем «Запускается…»
            if (await WaitExitAsync(p, _earlyExitWindow, ct).ConfigureAwait(false)) return await HandleEarlyExitAsync(p, log, s).ConfigureAwait(false);
            StartMonitor(p.Id, ticks, p, log);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Set(ServerStatus.Of(ServerState.Error, 0, ex.Message)); Say("Ошибка запуска: " + ex.Message);
            return "Ошибка запуска: " + ex.Message;
        }
    }

    private static async Task<bool> WaitExitAsync(Process p, TimeSpan window, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(window);
        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return p.HasExited; }
    }

    private static int? ExitCodeOf(Process? p) { try { return p is { HasExited: true } ? p.ExitCode : null; } catch (Exception) { return null; } }

    private static IReadOnlyList<string> LogTextOf(string? logFile) => logFile is null ? Array.Empty<string>() : LogArchive.ReadLast(logFile, 200).Select(l => l.Text).ToList();

    private async Task<string> HandleEarlyExitAsync(Process p, string log, OwnServerSettings s)
    {
        await Task.Delay(300).ConfigureAwait(false);                                 // дать системе дописать журнал
        var lines = LogTextOf(log);
        var msg = StartupDiagnosis.Analyze(ExitCodeOf(p), lines, s);
        TryDelete(_paths.PidFile);
        if (lines.Count > 0) { var now = DateTime.Now; LogLines?.Invoke(lines.Select(l => new LogLine(now, LogClassifier.Classify(l), l)).ToList()); }
        Set(ServerStatus.Of(ServerState.Error, s.MaxPlayers, msg)); Say(msg);
        return msg;
    }

    private void StopMonitor() { lock (_gate) { _monitorCts?.Cancel(); } }

    private void StopMapHost()
    {
        if (LocalMapHost.ReadPid(_paths.HostPidFile) is { } hp)
        {
            try { using var h = Process.GetProcessById(hp); if (!h.HasExited) { h.Kill(true); h.WaitForExit(3000); } } catch (Exception) { }
        }
        TryDelete(_paths.HostPidFile);
    }

    private void StartMonitor(int pid, long? startTicks, Process? proc, string? logFile)
    {
        lock (_gate) { _monitorCts?.Cancel(); _monitorCts = new CancellationTokenSource(); }
        var ct = _monitorCts!.Token;
        bool Alive() { if (proc is not null) { try { return !proc.HasExited; } catch (Exception) { return false; } } return IsOurServer(pid, startTicks); }
        _ = Task.Run(async () =>
        {
            var tick = 0; var rconOk = false; var started = DateTime.UtcNow;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var lines = _tail?.ReadNew() ?? Array.Empty<string>();
                    if (lines.Count > 0) { var now = DateTime.Now; LogLines?.Invoke(lines.Select(l => new LogLine(now, LogClassifier.Classify(l), l)).ToList()); }
                    if (!Alive())
                    {
                        var wasStop = _stopRequested; TryDelete(_paths.PidFile); StopMapHost();
                        var s = _config.Load();
                        if (wasStop) { Set(ServerStatus.Of(ServerState.Stopped, s.MaxPlayers, "Сервер остановлен.")); Say("Сервер остановлен."); }
                        else
                        {
                            var d = StartupDiagnosis.Analyze(ExitCodeOf(proc), LogTextOf(logFile), s);
                            Set(ServerStatus.Of(ServerState.Error, s.MaxPlayers, d)); Say(d);
                        }
                        return;
                    }
                    if (tick % 3 == 0 && Status.State != ServerState.Stopping)
                    {
                        var s = _config.Load();
                        var info = await Rcon.GetInfoAsync(s.RconPort, s.RconPassword, ct).ConfigureAwait(false);
                        if (info is not null)
                        {
                            if (!rconOk) { rconOk = true; Say($"Сервер запущен и принимает подключения (игровой порт {s.Port})."); }
                            Set(ServerStatus.Of(ServerState.Running, info.MaxPlayers > 0 ? info.MaxPlayers : s.MaxPlayers, null, pid, info.Players));
                        }
                        else if (!rconOk && Status.State != ServerState.Starting) Set(ServerStatus.Of(ServerState.Starting, s.MaxPlayers, "Сервер запускается…", pid));
                        else if (rconOk && DateTime.UtcNow - started > TimeSpan.FromSeconds(30)) Set(ServerStatus.Of(ServerState.Running, s.MaxPlayers, "RCON временно не отвечает", pid, Status.Players));
                    }
                    tick++;
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    /// <summary>Мягкая остановка командой quit (сервер сохраняет мир), а если за 45 секунд не завершился — принудительное завершение процесса.</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        var info = ReadPidInfo();
        if (info is not { } pi || !IsOurServer(pi.Pid, pi.StartTicks))
        {
            StopMonitor(); StopMapHost(); TryDelete(_paths.PidFile);
            var s0 = _config.Load(); Set(ServerStatus.Of(_paths.IsInstalled ? ServerState.Stopped : ServerState.NotInstalled, s0.MaxPlayers));
            return;
        }
        var p = pi.Pid;
        _stopRequested = true;
        var s = _config.Load();
        Set(ServerStatus.Of(ServerState.Stopping, s.MaxPlayers, "Останавливаю сервер, мир сохраняется…", p));
        Say("Останавливаю сервер…");
        var reply = await Rcon.ExecuteAsync(s.RconPort, s.RconPassword, "quit", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow.AddSeconds(reply is null ? 3 : 45);
        while (DateTime.UtcNow < deadline && IsOurServer(p, pi.StartTicks)) { ct.ThrowIfCancellationRequested(); await Task.Delay(500, ct).ConfigureAwait(false); }
        if (IsOurServer(p, pi.StartTicks))
        {
            Say("Сервер не ответил на остановку, завершаю процесс принудительно.");
            try { using var proc = Process.GetProcessById(p); proc.Kill(true); await proc.WaitForExitAsync(ct).ConfigureAwait(false); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ArgumentException) { }
        }
        // монитор сам сообщит «Сервер остановлен»; если он уже не работает (остановка вне приложения), обновим состояние здесь
        await Task.Delay(1500, ct).ConfigureAwait(false);
        if (Status.State == ServerState.Stopping) { StopMonitor(); TryDelete(_paths.PidFile); StopMapHost(); Set(ServerStatus.Of(ServerState.Stopped, s.MaxPlayers, "Сервер остановлен.")); }
    }

    public async Task<string?> RestartAsync(CancellationToken ct = default)
    {
        await StopAsync(ct).ConfigureAwait(false);
        return await StartAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Применяет изменения списка администраторов к работающему серверу (если он запущен): новые записи и удаления выполняются командами RCON.</summary>
    public async Task ApplyAdminsLiveAsync(IEnumerable<AdminEntry> current, IEnumerable<AdminEntry> previous, CancellationToken ct = default)
    {
        if (Status.State != ServerState.Running) return;
        var s = _config.Load();
        async Task Run(string cmd) => await Rcon.ExecuteAsync(s.RconPort, s.RconPassword, cmd, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        var cur = current.ToDictionary(e => e.SteamId); var prev = previous.ToDictionary(e => e.SteamId);
        foreach (var e in prev.Values.Where(e => !cur.ContainsKey(e.SteamId) || cur[e.SteamId].Role == AdminRole.Moderator != (e.Role == AdminRole.Moderator)))
            await Run((e.Role == AdminRole.Moderator ? "removemoderator " : "removeowner ") + e.SteamId).ConfigureAwait(false);
        foreach (var e in cur.Values.Where(e => !prev.ContainsKey(e.SteamId) || prev[e.SteamId].Role == AdminRole.Moderator != (e.Role == AdminRole.Moderator)))
        {
            var name = AdminRosterStore.CleanName(e.Name); if (name.Length == 0) name = e.SteamId;
            await Run($"{(e.Role == AdminRole.Moderator ? "moderatorid" : "ownerid")} {e.SteamId} \"{name}\" \"{e.Role}\"").ConfigureAwait(false);
        }
        await Run("server.writecfg").ConfigureAwait(false);
    }

    private static void TryDelete(string file) { try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { } }

    public void Dispose() { lock (_gate) { _monitorCts?.Cancel(); _monitorCts?.Dispose(); _monitorCts = null; } }   // сервер при закрытии программы продолжает работать
}
