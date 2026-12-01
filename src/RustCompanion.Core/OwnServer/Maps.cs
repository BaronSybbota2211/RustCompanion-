using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace RustCompanion.Core.OwnServer;

public sealed record MapEntry(string Id, string DisplayName, string FileName, long Size, string Sha256, DateTimeOffset AddedUtc);

public static class MapValidator
{
    public const long MinBytes = 1024;
    public const long MaxBytes = 1536L * 1024 * 1024;

    /// <summary>Проверка выбранного файла карты: расширение .map, разумный размер, файл читается и не пустой по содержимому.</summary>
    public static string? Validate(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "Файл карты не найден.";
            if (!string.Equals(Path.GetExtension(path), ".map", StringComparison.OrdinalIgnoreCase)) return "Нужен файл карты Rust с расширением .map.";
            var info = new FileInfo(path);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return "Ссылки на файлы не поддерживаются: выберите сам файл карты.";
            if (info.Length < MinBytes) return "Файл слишком мал для карты Rust.";
            if (info.Length > MaxBytes) return "Файл слишком велик для карты Rust.";
            var head = new byte[4096];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var n = fs.Read(head, 0, head.Length);
            if (n == 0 || head.Take(n).All(b => b == 0)) return "Файл пуст или повреждён.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Файл недоступен для чтения: " + ex.Message; }
    }
}

/// <summary>Библиотека пользовательских карт: файлы копируются в Server\Maps, сведения о них хранятся в Server\Config\maps.json (то и другое переживает очистку данных).</summary>
public sealed class MapLibrary
{
    private readonly OwnServerPaths _paths;
    public MapLibrary(OwnServerPaths paths) { _paths = paths; }

    public List<MapEntry> List() => JsonFile.Read<List<MapEntry>>(_paths.MapsFile) ?? new List<MapEntry>();
    public MapEntry? Get(string? id) => id is null ? null : List().FirstOrDefault(m => m.Id == id);
    public string FilePath(MapEntry e) => Path.Combine(_paths.Maps, e.FileName);

    /// <summary>Проверяет файл, копирует его в Maps (одинаковое содержимое повторно не копируется) и записывает сведения о карте.</summary>
    public async Task<MapEntry> ImportAsync(string sourcePath, CancellationToken ct = default)
    {
        var error = MapValidator.Validate(sourcePath);
        if (error is not null) throw new InvalidDataException(error);
        _paths.EnsureFolders();
        string hash;
        await using (var s = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, true))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)).ToLowerInvariant();
        var list = List();
        var existing = list.FirstOrDefault(m => m.Sha256 == hash && File.Exists(FilePath(m)));
        if (existing is not null) return existing;

        var display = Path.GetFileNameWithoutExtension(sourcePath);
        var safe = Regex.Replace(display, @"[^\p{L}\p{N}_-]+", "_").Trim('_'); if (safe.Length == 0) safe = "map"; if (safe.Length > 40) safe = safe[..40];
        var id = hash[..16];
        var fileName = $"{safe}-{id[..8]}.map";
        var dest = Path.Combine(_paths.Maps, fileName); var tmp = dest + ".copy";
        try
        {
            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, true))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
            File.Move(tmp, dest, true);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
        var entry = new MapEntry(id, display, fileName, new FileInfo(dest).Length, hash, DateTimeOffset.UtcNow);
        list.RemoveAll(m => m.Id == id); list.Add(entry);
        JsonFile.Write(_paths.MapsFile, list);
        return entry;
    }
}
