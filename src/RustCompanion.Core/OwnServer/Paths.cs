namespace RustCompanion.Core.OwnServer;

/// <summary>
/// Папки «Собственного сервера» внутри %LOCALAPPDATA%\RustCompanion\Server. Удаляется при очистке только DedicatedServer (и SteamCmd);
/// карты, конфигурации, список администраторов, резервные копии и журналы лежат в соседних папках и очисткой не затрагиваются.
/// </summary>
public sealed class OwnServerPaths
{
    public const int AppId = 258550;

    public string DataRoot { get; }
    public OwnServerPaths(string dataRoot) { DataRoot = Path.GetFullPath(dataRoot); }
    public static OwnServerPaths Default() => new(ResolveRoot(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RustCompanion"), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)));

    /// <summary>
    /// Корень данных. Рабочий комплект запуска ставил сервер в «простую» папку (README: C:\RustLocalServer), потому что SteamCMD и игры Unity плохо работают с путями из не-ASCII символов
    /// (например, профиль Windows с русским именем). Поэтому, если %LOCALAPPDATA% содержит не-ASCII символы, данные собираются в %ProgramData%\RustCompanion, а уже накопленные
    /// настройки, карты, журналы и копии из прежней папки копируются туда (копирование, исходные файлы не удаляются).
    /// </summary>
    public static string ResolveRoot(string localRoot, string commonDataRoot)
    {
        if (IsAscii(localRoot) || string.IsNullOrWhiteSpace(commonDataRoot) || !IsAscii(commonDataRoot)) return localRoot;
        var alt = Path.Combine(commonDataRoot, "RustCompanion");
        try
        {
            foreach (var name in new[] { "Config", "Maps", "Logs", "Backups" })
            {
                var from = Path.Combine(localRoot, "Server", name); var to = Path.Combine(alt, "Server", name);
                if (Directory.Exists(from) && !Directory.Exists(to)) CopyDirectory(from, to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* перенос необязателен: настройки просто создадутся заново */ }
        return alt;
    }

    public static bool IsAscii(string path) => path.All(c => c < 128);

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), false);
        foreach (var d in Directory.EnumerateDirectories(from)) CopyDirectory(d, Path.Combine(to, Path.GetFileName(d)));
    }

    public string Root => Path.Combine(DataRoot, "Server");
    public string DedicatedServer => Path.Combine(Root, "DedicatedServer");
    public string SteamCmd => Path.Combine(Root, "SteamCmd");
    public string Maps => Path.Combine(Root, "Maps");
    public string Config => Path.Combine(Root, "Config");
    public string Logs => Path.Combine(Root, "Logs");
    public string Backups => Path.Combine(Root, "Backups");

    public string RustExe => Path.Combine(DedicatedServer, "RustDedicated.exe");
    public string Manifest => Path.Combine(DedicatedServer, "steamapps", $"appmanifest_{AppId}.acf");
    public string SteamCmdExe => Path.Combine(SteamCmd, "steamcmd.exe");
    public string SettingsFile => Path.Combine(Config, "server.json");
    public string AdminsFile => Path.Combine(Config, "admins.json");
    public string MapsFile => Path.Combine(Config, "maps.json");
    public string PidFile => Path.Combine(Config, "server.pid");
    public string HostPidFile => Path.Combine(Config, "maphost.pid");
    public string CompanionLog => Path.Combine(Logs, "companion.log");

    /// <summary>Папка конфигурации сервера Rust (users.cfg и др.) для идентификатора сервера.</summary>
    public string ServerCfgDir(string identity) => Path.Combine(DedicatedServer, "server", identity, "cfg");

    /// <summary>
    /// Сервер установлен полностью: есть RustDedicated.exe и манифест Steam, а в манифесте (если в нём есть StateFlags) выставлен бит 4 «FullyInstalled».
    /// Прерванная загрузка оставляет и манифест, и часть файлов, но с другими флагами — такой сервер больше не считается установленным и не запускается.
    /// </summary>
    public bool IsInstalled
    {
        get
        {
            if (!File.Exists(RustExe) || !File.Exists(Manifest)) return false;
            var f = ManifestStateFlags;
            return f is null || (f.Value & 4) != 0;
        }
    }

    /// <summary>Установка начата, но не завершена (прервана): файлы или манифест есть, а сервер полностью не установлен. Загрузка продолжится с того места, где остановилась.</summary>
    public bool HasPartialInstall => !IsInstalled && (File.Exists(Manifest) || File.Exists(RustExe));

    /// <summary>StateFlags из appmanifest (4 = FullyInstalled, 6 = установлен, но есть обновление, 1026/1062 и т. п. — идёт или прервано обновление); null — манифеста или поля нет.</summary>
    public int? ManifestStateFlags
    {
        get
        {
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Manifest), "\"StateFlags\"\\s*\"(\\d+)\"");
                return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public void EnsureFolders() { foreach (var d in new[] { Root, Maps, Config, Logs, Backups }) Directory.CreateDirectory(d); }

    /// <summary>
    /// Можно ли удалять путь при очистке: только сами DedicatedServer или SteamCmd внутри Server, без ссылок (symlink/junction) и без выхода за пределы.
    /// Всё остальное (в том числе корень Server, Maps, Config, Backups) удалению не подлежит.
    /// </summary>
    public bool IsDeletable(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar);
            if (!Path.GetFileName(DataRoot.TrimEnd(Path.DirectorySeparatorChar)).Equals("RustCompanion", StringComparison.OrdinalIgnoreCase) && !AllowCustomRoot) return false;
            var allowed = new[] { DedicatedServer, SteamCmd }.Select(p => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar));
            if (!allowed.Contains(full, StringComparer.OrdinalIgnoreCase)) return false;
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            if (Directory.Exists(full) && new DirectoryInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            // сам Server и все его родители тоже не должны быть ссылками, иначе удаление ушло бы в чужую папку
            for (var d = new DirectoryInfo(root); d is not null && d.FullName.Length >= DataRoot.Length; d = d.Parent)
                if (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Для тестов во временной папке: разрешает корень данных с любым именем (рабочий путь всегда …\RustCompanion).</summary>
    public bool AllowCustomRoot { get; init; }
}
