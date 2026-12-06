using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using RustCompanion.Core.OwnServer;

namespace RustCompanion.App.ViewModels;

public sealed record ConsoleLineVm(string Time, string Text, string Kind);
public sealed record SessionItem(string Path, string Title);

/// <summary>Вкладка «Собственный сервер»: установка Rust Dedicated Server через SteamCMD, карта, запуск, администраторы, консоль и очистка. Вся логика — в RustCompanion.Core.OwnServer.</summary>
public sealed partial class OwnServerViewModel : ObservableObject
{
    private readonly OwnServerPaths _paths; private readonly OwnServerConfigStore _config; private readonly AdminRosterStore _roster; private readonly MapLibrary _maps;
    private readonly SteamCmdService _steam; private readonly OwnServerRuntime _runtime; private readonly OwnServerCleaner _cleaner;
    private readonly Progress<SteamCmdProgress> _progress;
    private readonly List<AdminEntry> _admins = new();
    private OwnServerSettings _settings = new();
    private CancellationTokenSource? _installCts; private bool _viewingHistory; private string _lastPhase = "";
    private ServerState _state = ServerState.Stopped;

    public ObservableCollection<ConsoleLineVm> ConsoleLines { get; } = new();
    public ObservableCollection<SessionItem> Sessions { get; } = new();
    public ObservableCollection<AdminEntry> Admins { get; } = new();
    public IReadOnlyList<AdminRole> Roles { get; } = Enum.GetValues<AdminRole>();

    // верхняя панель
    [ObservableProperty] private string _headerName = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _statusKind = "idle";
    [ObservableProperty] private int _players;
    [ObservableProperty] private int _maxPlayers;
    [ObservableProperty] private string _mapName = "";
    [ObservableProperty] private string _mapSizeText = "";
    [ObservableProperty] private string _seedText = "";
    [ObservableProperty] private string _portText = "";
    [ObservableProperty] private string _diskText = "считаю…";
    // установка
    [ObservableProperty] private string _installText = "";
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private bool _progressVisible;
    [ObservableProperty] private string _message = "";
    // настройки
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editPort = "";
    [ObservableProperty] private string _editMaxPlayers = "";
    [ObservableProperty] private string _editWorldSize = "";
    [ObservableProperty] private string _editSeed = "";
    // администраторы
    [ObservableProperty] private string _newSteamId = "";
    [ObservableProperty] private string _newName = "";
    [ObservableProperty] private AdminRole _newRole = AdminRole.Admin;
    [ObservableProperty] private AdminEntry? _selectedAdmin;
    // консоль
    [ObservableProperty] private SessionItem? _selectedSession;
    [ObservableProperty] private string _consoleModeText = "Текущий журнал";

    public bool IsLocalMode => true;
    public string FriendsModeNote => "Появится в будущей версии: в этой версии доступен только локальный сервер на 127.0.0.1.";

    public OwnServerViewModel(OwnServerPaths paths, OwnServerConfigStore config, AdminRosterStore roster, MapLibrary maps, SteamCmdService steam, OwnServerRuntime runtime, OwnServerCleaner cleaner)
    {
        _paths = paths; _config = config; _roster = roster; _maps = maps; _steam = steam; _runtime = runtime; _cleaner = cleaner;
        _progress = new Progress<SteamCmdProgress>(OnSteamProgress);
        _runtime.StatusChanged += s => UI(() => OnStatus(s));
        _runtime.Message += t => UI(() => AddLine("Companion", t));
        _runtime.LogLines += lines => UI(() => AddServerLines(lines));
        try { _paths.EnsureFolders(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = "Не удалось создать папку сервера: " + ex.Message; }
        LoadSettings(); LoadAdmins();
        _runtime.Attach();
        RefreshInstall(); OnStatus(_runtime.Status); LoadSessions(); LoadInitialConsole();
        _ = RefreshDiskAsync();
    }

    private static void UI(Action a) { var d = Application.Current?.Dispatcher; if (d is null || d.CheckAccess()) a(); else d.BeginInvoke(a); }

    // ---------- состояние ----------
    private void OnStatus(ServerStatus s)
    {
        _state = s.State; Players = s.Players; MaxPlayers = s.MaxPlayers > 0 ? s.MaxPlayers : _settings.MaxPlayers;
        (StatusText, StatusKind) = s.State switch
        {
            ServerState.NotInstalled => ("Сервер не установлен", "idle"),
            ServerState.Stopped => ("Остановлен", "idle"),
            ServerState.Starting => ("Запускается…", "warn"),
            ServerState.Running => ("Работает", "ok"),
            ServerState.Stopping => ("Останавливается…", "warn"),
            _ => ("Ошибка", "err")
        };
        if (s.State == ServerState.Error && !string.IsNullOrEmpty(s.Detail)) Message = s.Detail!;
        else if (s.State is ServerState.Starting && !string.IsNullOrEmpty(s.Detail)) Message = s.Detail!;
        UpdateCommands();
    }

    private void RefreshInstall()
    {
        IsInstalled = _paths.IsInstalled;
        InstallText = IsInstalled ? $"Установлен (сборка {SteamCmdService.ReadBuildId(_paths.Manifest) ?? "?"}), путь: {_paths.DedicatedServer}"
            : _paths.HasPartialInstall ? "Установка не завершена (прервана). Нажмите «Скачать сервер» — загрузка продолжится с того же места."
            : "Не установлен. Нажмите «Скачать сервер» — понадобится около 15 ГБ свободного места.";
        if (!IsInstalled && !_runtime.IsBusyOrRunning) { StatusText = "Сервер не установлен"; StatusKind = "idle"; }
        UpdateCommands();
    }

    private async Task RefreshDiskAsync()
    {
        try { var size = await _cleaner.MeasureAsync(); UI(() => DiskText = size == 0 ? "0 (не установлен)" : SteamCmdService.Gb(size)); }
        catch (Exception) { UI(() => DiskText = "не удалось определить"); }
    }

    private void UpdateCommands()
    {
        DownloadCommand.NotifyCanExecuteChanged(); UpdateServerCommand.NotifyCanExecuteChanged(); VerifyCommand.NotifyCanExecuteChanged(); CancelDownloadCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged(); StopCommand.NotifyCanExecuteChanged(); RestartCommand.NotifyCanExecuteChanged(); ConnectCommand.NotifyCanExecuteChanged();
        CleanCommand.NotifyCanExecuteChanged(); ImportSteamCmdCommand.NotifyCanExecuteChanged(); ChooseMapCommand.NotifyCanExecuteChanged(); ResetMapCommand.NotifyCanExecuteChanged(); SaveSettingsCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsBusyChanged(bool value) => UpdateCommands();

    private bool ServerActive => _state is ServerState.Starting or ServerState.Running or ServerState.Stopping;

    // ---------- настройки и карта ----------
    private void LoadSettings()
    {
        _settings = _config.Load();
        EditName = _settings.Name; EditPort = _settings.Port.ToString(CultureInfo.InvariantCulture); EditMaxPlayers = _settings.MaxPlayers.ToString(CultureInfo.InvariantCulture);
        EditWorldSize = _settings.WorldSize.ToString(CultureInfo.InvariantCulture); EditSeed = _settings.Seed.ToString(CultureInfo.InvariantCulture);
        ShowSettings();
    }

    private void ShowSettings()
    {
        HeaderName = _settings.Name; PortText = _settings.Port.ToString(CultureInfo.InvariantCulture); MaxPlayers = _settings.MaxPlayers;
        var map = _maps.Get(_settings.ActiveMapId);
        if (map is not null) { MapName = map.DisplayName + " (своя карта)"; MapSizeText = "задаётся картой"; SeedText = "—"; }
        else { MapName = "Процедурная карта"; MapSizeText = _settings.WorldSize.ToString(CultureInfo.InvariantCulture); SeedText = _settings.Seed.ToString(CultureInfo.InvariantCulture); }
    }

    /// <summary>Читает поля настроек, проверяет их и сохраняет в Server\Config\server.json. false — есть ошибка (текст в Message).</summary>
    private bool ApplySettings()
    {
        if (!int.TryParse(EditPort.Trim(), out var port) || !int.TryParse(EditMaxPlayers.Trim(), out var max) || !int.TryParse(EditWorldSize.Trim(), out var size) || !int.TryParse(EditSeed.Trim(), out var seed))
        { Message = "Порт, максимум игроков, размер карты и seed должны быть числами."; return false; }
        var next = _settings with { Name = EditName.Trim(), Port = port, MaxPlayers = max, WorldSize = size, Seed = seed };
        var errors = OwnServerSettingsRules.Validate(next);
        if (errors.Count > 0) { Message = errors[0]; return false; }
        try { _config.Save(next); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = "Не удалось сохранить настройки: " + ex.Message; return false; }
        _settings = next; ShowSettings(); return true;
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void SaveSettings()
    {
        if (ApplySettings()) Message = ServerActive ? "Настройки сохранены. Они применятся после перезапуска сервера." : "Настройки сохранены.";
    }
    private bool CanEdit() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task ChooseMapAsync()
    {
        var dlg = new OpenFileDialog { Title = "Выберите файл карты Rust", Filter = "Карты Rust (*.map)|*.map|Все файлы (*.*)|*.*", CheckFileExists = true };
        if (dlg.ShowDialog() != true) return;
        IsBusy = true;
        try
        {
            Message = "Проверяю и копирую карту…";
            var entry = await _maps.ImportAsync(dlg.FileName);
            _settings = _settings with { ActiveMapId = entry.Id }; _config.Save(_settings); ShowSettings();
            Message = $"Карта «{entry.DisplayName}» проверена, скопирована в папку Maps и подготовлена: при запуске сервер получит её через server.levelurl (file:///… путь к файлу в папке Maps)." + (ServerActive ? " Перезапустите сервер, чтобы карта применилась." : "");
            AddLine("Companion", $"Выбрана карта «{entry.DisplayName}» ({entry.Size / 1048576.0:0.0} МБ), файл: {_maps.FilePath(entry)}");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { Message = "Карта не выбрана: " + ex.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void ResetMap()
    {
        _settings = _settings with { ActiveMapId = null }; _config.Save(_settings); ShowSettings();
        Message = "Выбрана процедурная карта (размер и seed из настроек).";
    }

    // ---------- установка ----------
    [RelayCommand(CanExecute = nameof(CanDownload))] private Task DownloadAsync() => RunInstallAsync(validate: false);
    private bool CanDownload() => !IsBusy && !IsInstalled && !ServerActive;
    [RelayCommand(CanExecute = nameof(CanMaintain))] private Task UpdateServerAsync() => RunInstallAsync(validate: false);
    [RelayCommand(CanExecute = nameof(CanMaintain))] private Task VerifyAsync() => RunInstallAsync(validate: true);
    private bool CanMaintain() => !IsBusy && IsInstalled && !ServerActive;
    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void ImportSteamCmd()
    {
        var dlg = new OpenFileDialog { Title = "Укажите steamcmd.zip или steamcmd.exe", Filter = "SteamCMD (steamcmd.zip, steamcmd.exe)|steamcmd.zip;steamcmd.exe|Все файлы (*.*)|*.*", CheckFileExists = true };
        if (dlg.ShowDialog() != true) return;
        try { _steam.ImportSteamCmd(dlg.FileName); Message = "SteamCMD установлен вручную. Теперь нажмите «Скачать сервер»."; AddLine("Companion", "SteamCMD добавлен вручную: " + dlg.FileName); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { Message = "SteamCMD не добавлен: " + ex.Message; }
    }

    [RelayCommand]
    private void OpenSteamCmdFolder()
    {
        try { Directory.CreateDirectory(_paths.SteamCmd); Process.Start(new ProcessStartInfo(_paths.SteamCmd) { UseShellExecute = true }); } catch (Exception) { }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))] private void CancelDownload() { _installCts?.Cancel(); Message = "Отменяю загрузку…"; }
    private bool CanCancel() => IsBusy && _installCts is not null;

    private async Task RunInstallAsync(bool validate)
    {
        IsBusy = true; ProgressVisible = true; ProgressValue = 0; ProgressText = "Подготовка…"; _lastPhase = "";
        _installCts = new CancellationTokenSource(); UpdateCommands();
        try
        {
            AddLine("Companion", validate ? "Проверка файлов сервера через SteamCMD…" : IsInstalled ? "Обновление сервера через SteamCMD…" : "Загрузка Rust Dedicated Server (App ID 258550) через SteamCMD…");
            var r = await _steam.InstallOrUpdateAsync(validate, _progress, _installCts.Token);
            Message = r.Message; AddLine(r.Outcome == SteamCmdOutcome.Success ? "Companion" : "Error", r.Message);
            if (r.Outcome == SteamCmdOutcome.Success) { ProgressValue = 100; ProgressText = "Готово"; } else ProgressVisible = false;   // при ошибке полоса не должна висеть: причина — в сообщении выше
        }
        finally
        {
            _installCts.Dispose(); _installCts = null; IsBusy = false;
            _runtime.Attach(); RefreshInstall(); _ = RefreshDiskAsync();
        }
    }

    private void OnSteamProgress(SteamCmdProgress p)
    {
        if (p.Percent is { } v) { ProgressValue = v; ProgressText = $"{p.Phase}: {v:0.0}%"; }
        else if (p.Phase.Length > 0) ProgressText = p.Phase;
        if (p.Phase.Length > 0 && p.Phase != _lastPhase) { _lastPhase = p.Phase; AddLine(p.Phase == "Ошибка" ? "Error" : "Companion", "SteamCMD: " + p.Phase); }
        if (p.Phase is "" or "Ошибка" or "Повтор" || (p.Phase == "Готово")) AddLine(p.Phase == "Ошибка" ? "Error" : "Info", "[SteamCMD] " + p.Line);
    }

    // ---------- управление сервером ----------
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (!ApplySettings()) return;
        Message = "Запускаю сервер…";
        var err = await _runtime.StartAsync();
        if (err is not null) { Message = err; AddLine("Error", err); }
    }
    private bool CanStart() => IsInstalled && !IsBusy && _state is ServerState.Stopped or ServerState.Error;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync() { Message = "Останавливаю сервер…"; await _runtime.StopAsync(); }
    private bool CanStop() => _state is ServerState.Starting or ServerState.Running;

    [RelayCommand(CanExecute = nameof(CanRestart))]
    private async Task RestartAsync()
    {
        if (!ApplySettings()) return;
        Message = "Перезапускаю сервер…";
        var err = await _runtime.RestartAsync();
        if (err is not null) { Message = err; AddLine("Error", err); }
    }
    private bool CanRestart() => !IsBusy && _state is ServerState.Running or ServerState.Starting;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private void Connect()
    {
        var addr = $"127.0.0.1:{_settings.Port}";
        try { Process.Start(new ProcessStartInfo("steam://connect/" + addr) { UseShellExecute = true }); Message = $"Открываю Rust и подключаюсь к {addr} (нужен запущенный Steam и установленный Rust)."; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            try { Clipboard.SetText(addr); } catch (Exception) { }
            Message = $"Не удалось открыть Steam ({ex.Message}). Адрес {addr} скопирован: в игре нажмите F1 и введите connect {addr}.";
        }
    }
    private bool CanConnect() => _state == ServerState.Running;

    // ---------- администраторы ----------
    private void LoadAdmins() { _admins.Clear(); _admins.AddRange(_roster.Load()); ShowAdmins(); }
    private void ShowAdmins() { Admins.Clear(); foreach (var a in _admins) Admins.Add(a); }

    private async Task PersistAdminsAsync(List<AdminEntry> previous, string? okMessage = null)
    {
        try
        {
            _roster.Save(_admins);
            if (_paths.IsInstalled) UsersCfg.Write(_paths, _settings.Identity, _admins);
            ShowAdmins();
            await _runtime.ApplyAdminsLiveAsync(_admins, previous);
            Message = okMessage ?? (_paths.IsInstalled ? "Список сохранён, users.cfg обновлён." : "Список сохранён. users.cfg будет создан при запуске сервера.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = "Не удалось сохранить список: " + ex.Message; }
    }

    [RelayCommand]
    private async Task AddAdminAsync()
    {
        var prev = _admins.ToList();
        var err = AdminRosterStore.Add(_admins, NewSteamId, NewRole, NewName);
        if (err is not null) { Message = err; return; }
        NewSteamId = ""; NewName = "";
        await PersistAdminsAsync(prev);
    }

    [RelayCommand]
    private async Task RemoveAdminAsync()
    {
        if (SelectedAdmin is null) { Message = "Выберите игрока в списке."; return; }
        var prev = _admins.ToList(); AdminRosterStore.Remove(_admins, SelectedAdmin.SteamId);
        await PersistAdminsAsync(prev);
    }

    private async Task SetRoleAsync(AdminRole role)
    {
        if (SelectedAdmin is null) { Message = "Выберите игрока в списке."; return; }
        var prev = _admins.ToList(); AdminRosterStore.SetRole(_admins, SelectedAdmin.SteamId, role);
        await PersistAdminsAsync(prev);
    }
    [RelayCommand] private Task SetOwnerAsync() => SetRoleAsync(AdminRole.Owner);
    [RelayCommand] private Task SetAdminAsync() => SetRoleAsync(AdminRole.Admin);
    [RelayCommand] private Task SetModeratorAsync() => SetRoleAsync(AdminRole.Moderator);
    [RelayCommand] private Task SaveAdminsAsync() => PersistAdminsAsync(_admins.ToList(), null);

    // ---------- консоль ----------
    private void AddLine(string kind, string text)
    {
        UI(() =>
        {
            if (_viewingHistory) return;
            ConsoleLines.Add(new ConsoleLineVm(DateTime.Now.ToString("HH:mm:ss"), text, kind));
            if (ConsoleLines.Count > 3000) for (var i = 0; i < 500; i++) ConsoleLines.RemoveAt(0);
        });
    }

    private void AddServerLines(IReadOnlyList<LogLine> lines)
    {
        if (_viewingHistory) return;
        foreach (var l in lines) ConsoleLines.Add(new ConsoleLineVm(l.Time.ToString("HH:mm:ss"), l.Text, l.Kind.ToString()));
        if (ConsoleLines.Count > 3000) for (var i = 0; i < 500; i++) ConsoleLines.RemoveAt(0);
    }

    private void LoadSessions()
    {
        Sessions.Clear();
        foreach (var f in LogArchive.ListSessions(_paths))
        {
            var m = Regex.Match(System.IO.Path.GetFileName(f), @"rust-(\d{4})(\d{2})(\d{2})-(\d{2})(\d{2})(\d{2})");
            Sessions.Add(new SessionItem(f, m.Success ? $"{m.Groups[3].Value}.{m.Groups[2].Value}.{m.Groups[1].Value} {m.Groups[4].Value}:{m.Groups[5].Value}:{m.Groups[6].Value}" : System.IO.Path.GetFileName(f)));
        }
    }

    private void LoadInitialConsole()
    {
        var last = LogArchive.ListSessions(_paths).FirstOrDefault();
        if (last is null) { AddLine("Companion", "Журнал сервера появится после первого запуска."); return; }
        foreach (var l in LogArchive.ReadLast(last, 300)) ConsoleLines.Add(new ConsoleLineVm(l.Time.ToString("HH:mm:ss"), l.Text, l.Kind.ToString()));
        ConsoleLines.Add(new ConsoleLineVm(DateTime.Now.ToString("HH:mm:ss"), "— выше сообщения прошлого запуска —", "Companion"));
    }

    partial void OnSelectedSessionChanged(SessionItem? value)
    {
        if (value is null) return;
        _viewingHistory = true; ConsoleModeText = "Просмотр журнала от " + value.Title + " (новые сообщения не показываются)";
        ConsoleLines.Clear();
        foreach (var l in LogArchive.ReadLast(value.Path, 2000)) ConsoleLines.Add(new ConsoleLineVm("", l.Text, l.Kind.ToString()));
    }

    [RelayCommand]
    private void ShowLive()
    {
        _viewingHistory = false; SelectedSession = null; ConsoleModeText = "Текущий журнал"; ConsoleLines.Clear();
        var last = LogArchive.ListSessions(_paths).FirstOrDefault();
        if (last is not null) foreach (var l in LogArchive.ReadLast(last, 500)) ConsoleLines.Add(new ConsoleLineVm("", l.Text, l.Kind.ToString()));
        LoadSessions();
    }

    [RelayCommand] private void ClearConsole() => ConsoleLines.Clear();

    [RelayCommand]
    private void OpenLogs()
    {
        try { System.IO.Directory.CreateDirectory(_paths.Logs); Process.Start(new ProcessStartInfo(_paths.Logs) { UseShellExecute = true }); } catch (Exception) { }
    }

    // ---------- очистка ----------
    [RelayCommand(CanExecute = nameof(CanClean))]
    private async Task CleanAsync()
    {
        IsBusy = true;
        try
        {
            var size = await _cleaner.MeasureAsync();
            var text = $"Будет удалён Rust Dedicated Server и его установочные файлы — {SteamCmdService.Gb(size)}." + (_runtime.IsBusyOrRunning ? "\nРаботающий сервер будет остановлен." : "") +
                       "\nСохранённый мир внутри сервера тоже будет удалён.\n\nСохранятся: RustCompanion, настройки, список администраторов и SteamID64, пользовательские карты, конфигурации и резервные копии.\nПосле очистки сервер можно скачать заново.\n\nПродолжить?";
            if (MessageBox.Show(text, "Собственный сервер — очистка данных", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            if (_runtime.IsBusyOrRunning) { Message = "Останавливаю сервер…"; await _runtime.StopAsync(); }
            Message = "Удаляю файлы сервера…";
            var r = await _cleaner.CleanAsync();
            Message = r.Ok ? $"{r.Message} Освобождено {SteamCmdService.Gb(r.FreedBytes)}." : r.Message;
            AddLine(r.Ok ? "Companion" : "Error", Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { Message = "Очистка не выполнена: " + ex.Message; }
        finally { IsBusy = false; _runtime.Attach(); RefreshInstall(); ProgressVisible = false; _ = RefreshDiskAsync(); }
    }
    private bool CanClean() => !IsBusy;
}
