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
    public static OwnServerPaths Default() => new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RustCompanion"));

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

    public bool IsInstalled => File.Exists(RustExe) && File.Exists(Manifest);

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
