namespace RustCompanion.Core.OwnServer;

public sealed record CleanResult(bool Ok, long FreedBytes, string Message);

/// <summary>Безопасная очистка: удаляет только DedicatedServer и SteamCmd (проверяется путь), а карты, конфигурации, список администраторов, SteamID64 и резервные копии остаются.</summary>
public sealed class OwnServerCleaner
{
    private readonly OwnServerPaths _paths;
    public OwnServerCleaner(OwnServerPaths paths) { _paths = paths; }

    public IEnumerable<string> Targets => new[] { _paths.DedicatedServer, _paths.SteamCmd };

    public static long DirSize(string path, CancellationToken ct = default)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(path)) return 0;
            var stack = new Stack<string>(); stack.Push(path);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var d = new DirectoryInfo(stack.Pop());
                foreach (var f in d.EnumerateFiles()) { try { if (!f.Attributes.HasFlag(FileAttributes.ReparsePoint)) total += f.Length; } catch (IOException) { } }
                foreach (var s in d.EnumerateDirectories()) { if (!s.Attributes.HasFlag(FileAttributes.ReparsePoint)) stack.Push(s.FullName); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return total;
    }

    public Task<long> MeasureAsync(CancellationToken ct = default) => Task.Run(() => Targets.Sum(t => DirSize(t, ct)), ct);

    public Task<CleanResult> CleanAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        long freed = 0; var errors = new List<string>();
        foreach (var t in Targets)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(t)) continue;
            if (!_paths.IsDeletable(t)) { errors.Add("Путь не прошёл проверку и не удалён: " + t); continue; }
            var size = DirSize(t, ct);
            try { DeleteTree(t); freed += size; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add($"{Path.GetFileName(t)}: {ex.Message}"); }
        }
        return errors.Count == 0 ? new CleanResult(true, freed, "Сервер удалён. Карты, настройки, список администраторов и резервные копии сохранены.")
                                 : new CleanResult(false, freed, "Удалено не всё: " + string.Join("; ", errors));
    }, ct);

    private static void DeleteTree(string dir)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) { try { File.SetAttributes(f, FileAttributes.Normal); } catch (IOException) { } }
                Directory.Delete(dir, true); return;
            }
            catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(500); }
        }
    }
}
