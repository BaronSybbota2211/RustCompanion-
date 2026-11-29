using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace RustCompanion.Updates;

public static class FileHash
{
    public static async Task<string> Sha256Async(string path, CancellationToken ct = default)
    {
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    public static bool Equal(string? a, string? b) => a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Безопасная распаковка: без выхода за пределы папки (zip-slip), с ограничением числа файлов и общего размера.</summary>
public static class SafeZip
{
    public const int MaxFiles = 2000;
    public const long MaxTotalBytes = 1L * 1024 * 1024 * 1024;

    /// <summary>Распаковывает архив в <paramref name="destDir"/> и возвращает относительные пути файлов. Единственная корневая папка в архиве отбрасывается.</summary>
    public static IReadOnlyList<string> Extract(string zipPath, string destDir)
    {
        var destFull = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(zipPath);
        var files = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();     // каталоги пропускаем
        if (files.Count == 0) throw new InvalidDataException("Архив пуст.");
        if (files.Count > MaxFiles) throw new InvalidDataException("В архиве слишком много файлов.");
        long total = 0; foreach (var e in files) { total += e.Length; if (total > MaxTotalBytes) throw new InvalidDataException("Распакованный размер превышает допустимый."); }

        var names = files.Select(e => e.FullName.Replace('\\', '/')).ToList();
        string strip = "";
        if (!names.Contains("RustCompanion.exe", StringComparer.OrdinalIgnoreCase))
        {
            var first = names[0].Split('/')[0];
            if (first.Length > 0 && names.All(n => n.StartsWith(first + "/", StringComparison.Ordinal)) && names.Contains(first + "/RustCompanion.exe", StringComparer.OrdinalIgnoreCase)) strip = first + "/";
        }

        var result = new List<string>();
        foreach (var e in files)
        {
            var rel = e.FullName.Replace('\\', '/'); if (strip.Length > 0) rel = rel[strip.Length..];
            if (rel.Length == 0 || Path.IsPathRooted(rel) || rel.Contains(':') || rel.Split('/').Any(p => p == "..")) throw new InvalidDataException("Небезопасный путь в архиве: " + e.FullName);
            var target = Path.GetFullPath(Path.Combine(destFull, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Небезопасный путь в архиве: " + e.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            e.ExtractToFile(target, false);
            result.Add(rel.Replace('/', Path.DirectorySeparatorChar));
        }
        return result;
    }
}

public sealed record ApplyResult(bool Ok, string? Error, int Replaced);

/// <summary>
/// Установка новых файлов с откатом. Каждый файл сначала переименовывается в «.upd-old» (старый вариант), затем на его место переносится новый
/// (папка со свежими файлами лежит внутри папки программы, поэтому это переименования на одном диске). Любая ошибка возвращает всё как было.
/// Переименовать можно и запущенный exe (в том числе сам Updater.exe) — такие «.upd-old» удаляются при следующем запуске.
/// </summary>
public static class InstallApplier
{
    public const string BackupSuffix = ".upd-old";

    private sealed record Step(string Target, string Backup, bool HadOld);

    public static ApplyResult Apply(string stagingDir, string installDir, IReadOnlyList<string> relFiles)
    {
        var done = new List<Step>();
        try
        {
            foreach (var rel in relFiles)
            {
                var src = Path.Combine(stagingDir, rel); var dst = Path.Combine(installDir, rel);
                if (!File.Exists(src)) throw new FileNotFoundException("Нет подготовленного файла: " + rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                var backup = dst + BackupSuffix; var had = File.Exists(dst);
                if (had) { if (File.Exists(backup)) File.Delete(backup); File.Move(dst, backup); }
                done.Add(new Step(dst, backup, had));            // записываем до переноса нового файла: откат должен учесть и этот шаг
                File.Move(src, dst);
            }
        }
        catch (Exception ex)
        {
            var rollback = Rollback(done);
            return new ApplyResult(false, ex.Message + (rollback is null ? " Установленная версия восстановлена." : " Восстановить не всё: " + rollback), 0);
        }
        foreach (var s in done) { try { if (s.HadOld && File.Exists(s.Backup)) File.Delete(s.Backup); } catch (Exception) { /* занят запущенной программой — удалим при следующем запуске */ } }
        return new ApplyResult(true, null, done.Count);
    }

    /// <summary>Возвращает старые файлы; null — всё восстановлено, иначе описание проблем.</summary>
    private static string? Rollback(List<Step> done)
    {
        var problems = new List<string>();
        for (var i = done.Count - 1; i >= 0; i--)
        {
            var s = done[i];
            try
            {
                if (s.HadOld) { if (File.Exists(s.Target)) File.Delete(s.Target); File.Move(s.Backup, s.Target, true); }
                else if (File.Exists(s.Target)) File.Delete(s.Target);
            }
            catch (Exception ex) { problems.Add(Path.GetFileName(s.Target) + ": " + ex.Message); }
        }
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    /// <summary>Удаляет остатки прошлых обновлений: «.upd-old» и временные папки.</summary>
    public static void CleanupLeftovers(string installDir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(installDir, "*" + BackupSuffix, SearchOption.AllDirectories)) { try { File.Delete(f); } catch (Exception) { } }
            var staging = Path.Combine(installDir, StagingFolder);
            if (Directory.Exists(staging)) { try { Directory.Delete(staging, true); } catch (Exception) { } }
        }
        catch (Exception) { }
    }

    public const string StagingFolder = ".update-staging";
}

public static class InstalledVersion
{
    public const string MainExe = "RustCompanion.exe";

    /// <summary>Версия exe (FileVersion) или null, если файла нет или версия не читается.</summary>
    public static Version? Read(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return null;
            var v = FileVersionInfo.GetVersionInfo(exePath);
            return GitHubReleases.TryParseVersion(v.FileVersion ?? v.ProductVersion, out var ver) ? ver : null;
        }
        catch (Exception) { return null; }
    }
}
