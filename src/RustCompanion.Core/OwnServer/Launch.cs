using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RustCompanion.Core.OwnServer;

/// <summary>Параметры запуска RustDedicated.exe. Пользовательская карта подключается штатным способом — через server.levelurl (адрес раздаёт локальный HTTP-хост).</summary>
public static class ServerLaunchBuilder
{
    public const string LocalAddress = "127.0.0.1";

    public static string MapUrlPath(MapEntry map) => "/maps/" + map.Sha256[..16] + ".map";
    public static string MapUrl(OwnServerSettings s, MapEntry map) => $"http://{LocalAddress}:{s.MapHostPort.ToString(CultureInfo.InvariantCulture)}{MapUrlPath(map)}";

    public static string BuildArguments(OwnServerSettings s, string logFile, MapEntry? map)
    {
        var inv = CultureInfo.InvariantCulture;
        var a = new List<string>
        {
            "-batchmode", "-nographics", $"-logfile \"{logFile}\"",
            $"+server.port {s.Port.ToString(inv)}", $"+server.identity \"{s.Identity}\"", $"+server.hostname \"{s.Name}\"", $"+server.maxplayers {s.MaxPlayers.ToString(inv)}",
            $"+rcon.ip {LocalAddress}", $"+rcon.port {s.RconPort.ToString(inv)}", $"+rcon.password \"{s.RconPassword}\"", "+rcon.web 1",
        };
        // локальный режим: сервер слушает только 127.0.0.1 (режим «Играть с друзьями» появится позже и в этой версии недоступен)
        if (s.Mode == PlayMode.Local) a.Insert(2, $"+server.ip {LocalAddress}");
        if (map is not null) a.Add($"+server.levelurl \"{MapUrl(s, map)}\"");
        else a.AddRange(new[] { "+server.level \"Procedural Map\"", $"+server.worldsize {s.WorldSize.ToString(inv)}", $"+server.seed {s.Seed.ToString(inv)}" });
        return string.Join(' ', a);
    }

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
