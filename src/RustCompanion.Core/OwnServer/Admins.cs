using System.Text;

namespace RustCompanion.Core.OwnServer;

/// <summary>
/// Роли конфигуратора. В Rust есть только два уровня доступа: ownerid (полный доступ, «admin» в игре) и moderatorid.
/// Поэтому Owner и Admin пишутся как ownerid (разница — только подпись в users.cfg), Moderator — как moderatorid.
/// </summary>
public enum AdminRole { Owner, Admin, Moderator }

public sealed record AdminEntry(string SteamId, AdminRole Role, string Name);

public static class SteamId64
{
    /// <summary>SteamID64 обычного аккаунта: 17 цифр, 76561197960265728 + 32-битный номер.</summary>
    public static bool IsValid(string? id)
    {
        if (id is not { Length: 17 } || !id.All(char.IsAsciiDigit)) return false;
        return ulong.TryParse(id, out var v) && v >= 76561197960265728UL && v <= 76561197960265728UL + uint.MaxValue;
    }
}

public sealed class AdminRosterStore
{
    private readonly OwnServerPaths _paths;
    public AdminRosterStore(OwnServerPaths paths) { _paths = paths; }

    public List<AdminEntry> Load() => JsonFile.Read<List<AdminEntry>>(_paths.AdminsFile) ?? new List<AdminEntry>();
    public void Save(IEnumerable<AdminEntry> list) => JsonFile.Write(_paths.AdminsFile, list.ToList());

    /// <summary>Добавляет игрока; повторный SteamID64 обновляет роль и имя. Возвращает текст ошибки или null.</summary>
    public static string? Add(List<AdminEntry> list, string? steamId, AdminRole role, string? name)
    {
        var id = (steamId ?? "").Trim();
        if (!SteamId64.IsValid(id)) return "SteamID64 должен состоять из 17 цифр (пример: 76561198012345678).";
        var clean = CleanName(name);
        var i = list.FindIndex(e => e.SteamId == id);
        if (i >= 0) list[i] = new AdminEntry(id, role, clean.Length > 0 ? clean : list[i].Name); else list.Add(new AdminEntry(id, role, clean));
        return null;
    }

    public static bool Remove(List<AdminEntry> list, string steamId) => list.RemoveAll(e => e.SteamId == steamId) > 0;

    public static bool SetRole(List<AdminEntry> list, string steamId, AdminRole role)
    {
        var i = list.FindIndex(e => e.SteamId == steamId);
        if (i < 0) return false;
        list[i] = list[i] with { Role = role }; return true;
    }

    public static string CleanName(string? name)
    {
        var s = new string((name ?? "").Where(c => !char.IsControl(c) && c != '"' && c != '\\').ToArray()).Trim();
        return s.Length > 40 ? s[..40] : s;
    }
}

/// <summary>Штатный users.cfg сервера Rust: строки «ownerid ID "имя" "причина"» и «moderatorid ID "имя" "причина"».</summary>
public static class UsersCfg
{
    public static string Render(IEnumerable<AdminEntry> entries)
    {
        var sb = new StringBuilder("// Создано Rust Companion («Собственный сервер»). Список редактируется в программе; ручные правки будут перезаписаны.\n");
        foreach (var e in entries.Where(x => SteamId64.IsValid(x.SteamId)))
        {
            var cmd = e.Role == AdminRole.Moderator ? "moderatorid" : "ownerid";
            var name = AdminRosterStore.CleanName(e.Name); if (name.Length == 0) name = e.SteamId;
            sb.Append(cmd).Append(' ').Append(e.SteamId).Append(" \"").Append(name).Append("\" \"").Append(e.Role).Append("\"\n");
        }
        return sb.ToString();
    }

    /// <summary>Записывает users.cfg в папку cfg сервера (создаёт её при необходимости).</summary>
    public static string Write(OwnServerPaths paths, string identity, IEnumerable<AdminEntry> entries)
    {
        var dir = paths.ServerCfgDir(identity); Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "users.cfg");
        var tmp = file + ".tmp"; File.WriteAllText(tmp, Render(entries), new UTF8Encoding(false)); File.Move(tmp, file, true);
        return file;
    }
}
