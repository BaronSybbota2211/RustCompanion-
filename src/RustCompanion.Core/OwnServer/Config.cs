using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RustCompanion.Core.OwnServer;

public enum PlayMode { Local, Friends }

/// <summary>Настройки собственного сервера (хранятся в Server\Config\server.json и переживают очистку данных).</summary>
public sealed record OwnServerSettings
{
    public string Name { get; init; } = "Собственный сервер";
    public int Port { get; init; } = 28015;
    public int RconPort { get; init; } = 28016;
    public string RconPassword { get; init; } = "";
    public int MaxPlayers { get; init; } = 10;
    public string Identity { get; init; } = "rustcompanion";
    public int WorldSize { get; init; } = 3000;
    public int Seed { get; init; } = 12345;
    /// <summary>Идентификатор выбранной пользовательской карты (из MapLibrary); пусто — процедурная карта по размеру и seed.</summary>
    public string? ActiveMapId { get; init; }
    public int MapHostPort { get; init; } = 28080;
    [JsonConverter(typeof(JsonStringEnumConverter))] public PlayMode Mode { get; init; } = PlayMode.Local;
}

public static class OwnServerSettingsRules
{
    private static readonly Regex IdentityRx = new(@"^[A-Za-z0-9_-]{1,32}$", RegexOptions.Compiled);

    public static IReadOnlyList<string> Validate(OwnServerSettings s)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 64 || s.Name.Any(c => char.IsControl(c) || c == '"' || c == '\\')) e.Add("Название: 1–64 символа, без кавычек, обратной косой черты и управляющих символов.");
        if (s.Port is < 1024 or > 65535) e.Add("Игровой порт должен быть от 1024 до 65535.");
        if (s.RconPort is < 1024 or > 65535) e.Add("Порт RCON должен быть от 1024 до 65535.");
        if (s.MapHostPort is < 1024 or > 65535) e.Add("Порт раздачи карты должен быть от 1024 до 65535.");
        if (new[] { s.Port, s.RconPort, s.MapHostPort }.Distinct().Count() != 3) e.Add("Игровой порт, порт RCON и порт раздачи карты должны различаться.");
        if (s.MaxPlayers is < 1 or > 500) e.Add("Максимум игроков: от 1 до 500.");
        if (!IdentityRx.IsMatch(s.Identity ?? "")) e.Add("Идентификатор сервера: латиница, цифры, «_» и «-», до 32 символов.");
        if (s.WorldSize is < 1000 or > 6000) e.Add("Размер карты: от 1000 до 6000.");
        if (s.Seed < 0) e.Add("Seed не может быть отрицательным.");
        return e;
    }

    public static string NewPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
}

/// <summary>Чтение и атомарная запись JSON-файлов конфигурации (сначала временный файл, затем замена).</summary>
public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    public static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : null; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, true);
    }
}

public sealed class OwnServerConfigStore
{
    private readonly OwnServerPaths _paths;
    public OwnServerConfigStore(OwnServerPaths paths) { _paths = paths; }

    /// <summary>Загружает настройки; при первом запуске создаёт их с уникальным паролем RCON (виден только локально).</summary>
    public OwnServerSettings Load()
    {
        var s = JsonFile.Read<OwnServerSettings>(_paths.SettingsFile) ?? new OwnServerSettings();
        if (string.IsNullOrEmpty(s.RconPassword)) { s = s with { RconPassword = OwnServerSettingsRules.NewPassword() }; Save(s); }
        return s;
    }

    public void Save(OwnServerSettings s) => JsonFile.Write(_paths.SettingsFile, s);
}
