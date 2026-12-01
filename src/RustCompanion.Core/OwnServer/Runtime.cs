using System.Diagnostics;
using System.Net.Sockets;

namespace RustCompanion.Core.OwnServer;

public enum ServerState { NotInstalled, Stopped, Starting, Running, Stopping, Error }

public sealed record ServerStatus(ServerState State, int Players, int MaxPlayers, string? Detail, int? Pid)
{
    public static ServerStatus Of(ServerState s, int max = 0, string? detail = null, int? pid = null, int players = 0) => new(s, players, max, detail, pid);
}

/// <summary>
/// Запуск и остановка RustDedicated.exe отдельным процессом. Сервер пишет журнал сам (-logfile) и не связан с окном RustCompanion: после закрытия программы он продолжает работать,
/// а при следующем запуске программа находит его по сохранённому PID (Attach). Пользовательская карта раздаётся локальным хостом-процессом через server.levelurl.
/// </summary>
public sealed class OwnServerRuntime : IDisposable
{
    private readonly OwnServerPaths _paths; private readonly OwnServerConfigStore _config; private readonly AdminRosterStore _roster; private readonly MapLibrary _maps;
    private readonly object _gate = new(); private CancellationTokenSource? _monitorCts; private LogTail? _tail;
    private bool _stopRequested;

    public ServerStatus Status { get; private set; }
    public event Action<ServerStatus>? StatusChanged;
    public event Action<string>? Message;                     // сообщения RustCompanion (ход запуска, ошибки)
    public event Action<IReadOnlyList<LogLine>>? LogLines;    // новые строки журнала сервера

    public OwnServerRuntime(OwnServerPaths paths, OwnServerConfigStore config, AdminRosterStore roster, MapLibrary maps)
    {
        _paths = paths; _config = config; _roster = roster; _maps = maps;
        Status = ServerStatus.Of(paths.IsInstalled ? ServerState.Stopped : ServerState.NotInstalled);
    }

    public bool IsBusyOrRunning => Status.State is ServerState.Starting or ServerState.Running or ServerState.Stopping;

    private void Say(string text) { LogArchive.AppendCompanion(_paths, text); Message?.Invoke(text); }
    private void Set(ServerStatus s) { Status = s; StatusChanged?.Invoke(s); }

    /// <summary>Вызывать при старте программы и после установки/очистки: находит уже работающий сервер или обновляет состояние «установлен / не установлен».</summary>
    public void Attach()
    {
        var s = _config.Load();
        var pid = LocalMapHost.ReadPid(_paths.PidFile);
        if (pid is { } p && IsOurServer(p))
        {
            var latest = LogArchive.ListSessions(_paths).FirstOrDefault();
            _tail = latest is null ? null : new LogTail(latest, fromEnd: false);
            Set(ServerStatus.Of(ServerState.Starting, s.MaxPlayers, "Сервер уже запущен, подключаюсь…", p));
            Say("Найден запущенный сервер (PID " + p + "), продолжаю наблюдение.");
            StartMonitor(p);
        }
        else
        {
            TryDelete(_paths.PidFile);
            if (!IsBusyOrRunning) Set(ServerStatus.Of(_paths.IsInstalled ? ServerState.Stopped : ServerState.NotInstalled, s.MaxPlayers));
        }
    }

    public async Task<string?> StartAsync(CancellationToken ct = default)
    {
        lock (_gate) { if (Status.State is ServerState.Starting or ServerState.Running or ServerState.Stopping) return "Сервер уже запущен или выполняет операцию."; }
        try
        {
            if (!_paths.IsInstalled) return "Сервер не установлен: сначала нажмите «Скачать сервер».";
            var s = _config.Load();
            if (s.Mode != PlayMode.Local) return "Режим «Играть с друзьями» пока недоступен: запускается только локальный сервер.";
            var errors = OwnServerSettingsRules.Validate(s);
            if (errors.Count > 0) return errors[0];
            MapEntry? map = null;
            if (!string.IsNullOrEmpty(s.ActiveMapId))
            {
                map = _maps.Get(s.ActiveMapId);
                if (map is null || !File.Exists(_maps.FilePath(map))) return "Выбранная карта не найдена в папке Maps. Выберите карту заново.";
            }
            var ports = new List<(int Port, string Name)> { (s.Port, "игровой"), (s.RconPort, "RCON") }; if (map is not null) ports.Add((s.MapHostPort, "раздачи карты"));
            foreach (var (port, name) in ports) if (!ServerLaunchBuilder.IsPortFree(port)) return $"Порт {port} ({name}) занят другой программой. Измените порт в настройках сервера.";

            _stopRequested = false;
            Set(ServerStatus.Of(ServerState.Starting, s.MaxPlayers, "Подготовка запуска…"));
            _paths.EnsureFolders();
            var usersCfg = UsersCfg.Write(_paths, s.Identity, _roster.Load());
            Say("Список администраторов записан: " + usersCfg);

            if (map is not null)
            {
                Say($"Запускаю локальную раздачу карты «{map.DisplayName}» (server.levelurl)…");
                var hostErr = await StartMapHostAsync(s, map, ct).ConfigureAwait(false);
                if (hostErr is not null) { Set(ServerStatus.Of(ServerState.Stopped, s.MaxPlayers, hostErr)); return hostErr; }
            }

            var log = LogArchive.NewSessionFile(_paths); LogArchive.Prune(_paths);
            var psi = new ProcessStartInfo(_paths.RustExe, ServerLaunchBuilder.BuildArguments(s, log, map))
            { WorkingDirectory = _paths.DedicatedServer, UseShellExecute = false, CreateNoWindow = true };
            Say("Запускаю RustDedicated.exe (порт " + s.Port + ")…");
            var p = Process.Start(psi);
            if (p is null) { StopMapHost(); Set(ServerStatus.Of(ServerState.Stopped, s.MaxPlayers)); return "Не удалось запустить RustDedicated.exe."; }
            File.WriteAllText(_paths.PidFile, p.Id.ToString());
            _tail = new LogTail(log);
            Set(ServerStatus.Of(ServerState.Starting, s.MaxPlayers, "Сервер запускается: загрузка и генерация мира может занять несколько минут.", p.Id));
            StartMonitor(p.Id);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StopMapHost(); Set(ServerStatus.Of(ServerState.Error, 0, ex.Message)); Say("Ошибка запуска: " + ex.Message);
            return "Ошибка запуска: " + ex.Message;
        }
    }

    private async Task<string?> StartMapHostAsync(OwnServerSettings s, MapEntry map, CancellationToken ct)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return "Не найден исполняемый файл RustCompanion для раздачи карты.";
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var a in OwnServerHostMode.BuildArgs(_maps.FilePath(map), ServerLaunchBuilder.MapUrlPath(map), s.MapHostPort, _paths.PidFile)) psi.ArgumentList.Add(a);
        var host = Process.Start(psi);
        if (host is null) return "Не удалось запустить раздачу карты.";
        File.WriteAllText(_paths.HostPidFile, host.Id.ToString());
        for (var i = 0; i < 40; i++)                                          // ждём, пока хост начнёт принимать соединения (до ~10 с)
        {
            ct.ThrowIfCancellationRequested();
            if (host.HasExited) return "Раздача карты не запустилась (порт " + s.MapHostPort + " занят?).";
            try { using var c = new TcpClient(); await c.ConnectAsync(ServerLaunchBuilder.LocalAddress, s.MapHostPort, ct).ConfigureAwait(false); return null; }
            catch (SocketException) { await Task.Delay(250, ct).ConfigureAwait(false); }
        }
        return "Раздача карты не ответила вовремя.";
    }

    private void StopMapHost()
    {
        if (LocalMapHost.ReadPid(_paths.HostPidFile) is { } hp) { try { using var h = Process.GetProcessById(hp); if (!h.HasExited) h.Kill(true); } catch (Exception) { } }
        TryDelete(_paths.HostPidFile);
    }

    private bool IsOurServer(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited || !p.ProcessName.Equals("RustDedicated", StringComparison.OrdinalIgnoreCase)) return false;
            try { var path = p.MainModule?.FileName; if (path is not null && !path.Equals(_paths.RustExe, StringComparison.OrdinalIgnoreCase)) return false; } catch (Exception) { }
            return true;
        }
        catch (Exception) { return false; }
    }

    private void StartMonitor(int pid)
    {
        lock (_gate) { _monitorCts?.Cancel(); _monitorCts = new CancellationTokenSource(); }
        var ct = _monitorCts!.Token;
        _ = Task.Run(async () =>
        {
            var tick = 0; var rconOk = false; var started = DateTime.UtcNow;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var lines = _tail?.ReadNew() ?? Array.Empty<string>();
                    if (lines.Count > 0) { var now = DateTime.Now; LogLines?.Invoke(lines.Select(l => new LogLine(now, LogClassifier.Classify(l), l)).ToList()); }
                    if (!IsOurServer(pid))
                    {
                        var wasStop = _stopRequested; TryDelete(_paths.PidFile); StopMapHost();
                        var max = _config.Load().MaxPlayers;
                        if (wasStop) { Set(ServerStatus.Of(ServerState.Stopped, max, "Сервер остановлен.")); Say("Сервер остановлен."); }
                        else { var d = "Сервер завершился неожиданно. Подробности — в консоли и журнале."; Set(ServerStatus.Of(ServerState.Error, max, d)); Say(d); }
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
        var pid = LocalMapHost.ReadPid(_paths.PidFile);
        if (pid is not { } p || !IsOurServer(p)) { StopMapHost(); TryDelete(_paths.PidFile); var s0 = _config.Load(); Set(ServerStatus.Of(_paths.IsInstalled ? ServerState.Stopped : ServerState.NotInstalled, s0.MaxPlayers)); return; }
        _stopRequested = true;
        var s = _config.Load();
        Set(ServerStatus.Of(ServerState.Stopping, s.MaxPlayers, "Останавливаю сервер, мир сохраняется…", p));
        Say("Останавливаю сервер…");
        var reply = await Rcon.ExecuteAsync(s.RconPort, s.RconPassword, "quit", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow.AddSeconds(reply is null ? 3 : 45);
        while (DateTime.UtcNow < deadline && IsOurServer(p)) { ct.ThrowIfCancellationRequested(); await Task.Delay(500, ct).ConfigureAwait(false); }
        if (IsOurServer(p))
        {
            Say("Сервер не ответил на остановку, завершаю процесс принудительно.");
            try { using var proc = Process.GetProcessById(p); proc.Kill(true); await proc.WaitForExitAsync(ct).ConfigureAwait(false); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException) { }
        }
        // монитор сам сообщит «Сервер остановлен»; если он уже не работает (остановка вне приложения), обновим состояние здесь
        await Task.Delay(1500, ct).ConfigureAwait(false);
        if (Status.State == ServerState.Stopping) { TryDelete(_paths.PidFile); StopMapHost(); Set(ServerStatus.Of(ServerState.Stopped, s.MaxPlayers, "Сервер остановлен.")); }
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
