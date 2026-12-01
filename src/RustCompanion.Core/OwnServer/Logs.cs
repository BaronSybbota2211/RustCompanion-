using System.Text;
using System.Text.RegularExpressions;

namespace RustCompanion.Core.OwnServer;

public enum LogKind { Info, Startup, Map, Join, Leave, Chat, Warning, Error, Companion }
public sealed record LogLine(DateTime Time, LogKind Kind, string Text);

public static class LogClassifier
{
    private static readonly Regex JoinRx = new(@"\bjoined \[", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LeaveRx = new(@"\bdisconnecting\b|\bdisconnected\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MapRx = new(@"levelurl|\b(map|level|world|terrain)\b.*\b(load|loaded|loading|generat|download|saved)|\b(load|generat|download)\w*\b.*\b(map|level|world)\b|Procedural Map|Custom map", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex StartRx = new(@"server startup complete|steam(?:works)? (?:server|initialized)|initializ|starting|loading prefab|rcon|listening|server\.(?:port|identity)|loaded (?:bundles|assets)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ErrRx = new(@"exception|\berror\b|failed|\bfatal\b|nullreference|cannot|unable to", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static LogKind Classify(string line)
    {
        if (line.StartsWith("[RustCompanion]", StringComparison.Ordinal)) return LogKind.Companion;
        if (line.Contains("[CHAT]", StringComparison.OrdinalIgnoreCase)) return LogKind.Chat;
        if (JoinRx.IsMatch(line)) return LogKind.Join;
        if (LeaveRx.IsMatch(line)) return LogKind.Leave;
        if (ErrRx.IsMatch(line)) return LogKind.Error;
        if (line.Contains("warning", StringComparison.OrdinalIgnoreCase)) return LogKind.Warning;
        if (MapRx.IsMatch(line)) return LogKind.Map;
        if (StartRx.IsMatch(line)) return LogKind.Startup;
        return LogKind.Info;
    }
}

/// <summary>Чтение файла журнала сервера по мере роста (сервер пишет его сам через -logfile и от окна RustCompanion не зависит).</summary>
public sealed class LogTail
{
    private readonly string _path; private long _offset; private string _partial = "";
    public LogTail(string path, bool fromEnd = false) { _path = path; if (fromEnd && File.Exists(path)) _offset = new FileInfo(path).Length; }

    public IReadOnlyList<string> ReadNew()
    {
        var lines = new List<string>();
        try
        {
            if (!File.Exists(_path)) return lines;
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < _offset) { _offset = 0; _partial = ""; }          // файл пересоздан
            if (fs.Length == _offset) return lines;
            fs.Seek(_offset, SeekOrigin.Begin);
            var buf = new byte[Math.Min(fs.Length - _offset, 4_000_000)];
            var n = fs.Read(buf, 0, buf.Length); _offset += n;
            var text = _partial + Encoding.UTF8.GetString(buf, 0, n);
            var parts = text.Split('\n');
            _partial = parts[^1];
            for (var i = 0; i < parts.Length - 1; i++) { var l = parts[i].TrimEnd('\r'); if (l.Length > 0) lines.Add(l); }
        }
        catch (IOException) { }
        return lines;
    }
}

/// <summary>Архив журналов: сессии сервера (rust-*.log) и сообщения RustCompanion (companion.log) лежат в Server\Logs.</summary>
public static class LogArchive
{
    public const int KeepSessions = 20;

    public static string NewSessionFile(OwnServerPaths paths) { Directory.CreateDirectory(paths.Logs); return Path.Combine(paths.Logs, $"rust-{DateTime.Now:yyyyMMdd-HHmmss}.log"); }

    public static IReadOnlyList<string> ListSessions(OwnServerPaths paths) =>
        Directory.Exists(paths.Logs) ? Directory.EnumerateFiles(paths.Logs, "rust-*.log").OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();

    public static void Prune(OwnServerPaths paths)
    {
        foreach (var f in ListSessions(paths).Skip(KeepSessions)) { try { File.Delete(f); } catch (IOException) { } }
        try { var c = new FileInfo(paths.CompanionLog); if (c.Exists && c.Length > 2_000_000) File.WriteAllLines(paths.CompanionLog, File.ReadLines(paths.CompanionLog).TakeLast(2000)); } catch (IOException) { }
    }

    public static IReadOnlyList<LogLine> ReadLast(string file, int maxLines)
    {
        try
        {
            if (!File.Exists(file)) return Array.Empty<LogLine>();
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var q = new Queue<string>();
            string? l; while ((l = sr.ReadLine()) is not null) { if (l.Length == 0) continue; q.Enqueue(l); if (q.Count > maxLines) q.Dequeue(); }
            var stamp = File.GetLastWriteTime(file);
            return q.Select(x => new LogLine(stamp, LogClassifier.Classify(x), x)).ToList();
        }
        catch (IOException) { return Array.Empty<LogLine>(); }
    }

    public static void AppendCompanion(OwnServerPaths paths, string text)
    {
        try { Directory.CreateDirectory(paths.Logs); File.AppendAllText(paths.CompanionLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [RustCompanion] {text}{Environment.NewLine}", Encoding.UTF8); }
        catch (IOException) { }
    }
}
