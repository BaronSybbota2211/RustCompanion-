using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RustCompanion.Core.OwnServer;

/// <summary>Параметры запуска RustDedicated.exe. Пользовательская карта подключается штатным способом — через server.levelurl (адрес раздаёт локальный HTTP-хост).</summary>
public static class ServerLaunchBuilder
{
    public const string LocalAddress = "127.0.0.1";

    public static string MapUrlPath(MapEntry map) => "/maps/" + map.Sha256[..16] + ".map";
    /// <summary>Адрес карты через локальный HTTP-хост (для будущего режима «Играть с друзьями», когда карту должны скачивать чужие компьютеры). В локальном режиме не используется.</summary>
    public static string MapUrl(OwnServerSettings s, MapEntry map) => $"http://{LocalAddress}:{s.MapHostPort.ToString(CultureInfo.InvariantCulture)}{MapUrlPath(map)}";

    /// <summary>
    /// Адрес карты для server.levelurl в локальном режиме: file:///C:/папка/maps/карта.map. Так сделан рабочий комплект запуска (START_SERVER.bat): сервер и клиент на одном
    /// компьютере читают файл прямо с диска, без HTTP-хоста и без отдельных процессов. Пробелы и не-ASCII символы кодируются в %XX.
    /// </summary>
    public static string MapFileUrl(string mapFilePath) => new Uri(Path.GetFullPath(mapFilePath)).AbsoluteUri;

    /// <summary>Параметры запуска как в рабочем комплекте (-batchmode, порт, identity, hostname, maxplayers, RCON) плюс -logfile; карта — через server.levelurl или процедурная.</summary>
    public static string BuildArguments(OwnServerSettings s, string logFile, string? levelUrl)
    {
        var inv = CultureInfo.InvariantCulture;
        var a = new List<string>
        {
            "-batchmode", $"-logfile \"{logFile}\"",
            $"+server.port {s.Port.ToString(inv)}", $"+server.identity \"{s.Identity}\"", $"+server.hostname \"{s.Name}\"", $"+server.maxplayers {s.MaxPlayers.ToString(inv)}",
            $"+rcon.ip {LocalAddress}", $"+rcon.port {s.RconPort.ToString(inv)}", $"+rcon.password \"{s.RconPassword}\"", "+rcon.web 1",
        };
        if (levelUrl is not null) a.Add($"+server.levelurl \"{levelUrl}\"");
        else a.AddRange(new[] { "+server.level \"Procedural Map\"", $"+server.worldsize {s.WorldSize.ToString(inv)}", $"+server.seed {s.Seed.ToString(inv)}" });
        return string.Join(' ', a);
    }

    /// <summary>Вариант с адресом карты через локальный HTTP-хост (см. <see cref="MapUrl"/>).</summary>
    public static string BuildArguments(OwnServerSettings s, string logFile, MapEntry? map) => BuildArguments(s, logFile, map is null ? null : MapUrl(s, map));

    /// <summary>Строка запуска для журнала: пароль RCON скрыт.</summary>
    public static string MaskSecrets(string arguments) => System.Text.RegularExpressions.Regex.Replace(arguments, "(\\+rcon\\.password\\s+)\"[^\"]*\"", "$1\"***\"");

    /// <summary>Свободен ли TCP/UDP-порт на локальном адресе (проверка перед запуском).</summary>
    public static bool IsPortFree(int port)
    {
        try
        {
            var tcp = new TcpListener(IPAddress.Loopback, port); tcp.Start(); tcp.Stop();
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            return true;
        }
        catch (SocketException) { return false; }
    }
}
