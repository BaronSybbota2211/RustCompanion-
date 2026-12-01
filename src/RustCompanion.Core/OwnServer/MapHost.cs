using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RustCompanion.Core.OwnServer;

/// <summary>
/// Минимальный локальный HTTP-хост одного файла карты: адрес из server.levelurl, откуда сервер (и клиенты при подключении) скачивают пользовательскую карту.
/// Слушает только 127.0.0.1 и отдаёт один путь; всё остальное — 404. Работает в отдельном процессе (см. OwnServerHostMode), чтобы не зависеть от окна RustCompanion.
/// </summary>
public static class LocalMapHost
{
    public static async Task RunAsync(string mapFile, string urlPath, int port, string? watchPidFile, CancellationToken ct,
        Action<int>? onListening = null, TimeSpan? startupGrace = null, TimeSpan? checkEvery = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, port); listener.Start();
        onListening?.Invoke(((IPEndPoint)listener.LocalEndpoint).Port);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = DateTime.UtcNow; var grace = startupGrace ?? TimeSpan.FromMinutes(3); var every = checkEvery ?? TimeSpan.FromSeconds(5);
        // хост закрывается сам, когда сервер Rust (его PID записан в файле) перестал работать
        var watcher = watchPidFile is null ? Task.CompletedTask : Task.Run(async () =>
        {
            try { while (!cts.IsCancellationRequested) { await Task.Delay(every, cts.Token).ConfigureAwait(false); if (DateTime.UtcNow - started > grace && !PidFileAlive(watchPidFile)) cts.Cancel(); } }
            catch (OperationCanceledException) { }
        });
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleAsync(client, mapFile, urlPath, cts.Token));
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); cts.Cancel(); try { await watcher.ConfigureAwait(false); } catch (Exception) { } }
    }

    private static async Task HandleAsync(TcpClient client, string mapFile, string urlPath, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = client.SendTimeout = 60000;
                var stream = client.GetStream();
                var buf = new byte[8192]; var len = 0;
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct); headerCts.CancelAfter(TimeSpan.FromSeconds(10));
                while (len < buf.Length)
                {
                    var n = await stream.ReadAsync(buf.AsMemory(len), headerCts.Token).ConfigureAwait(false);
                    if (n == 0) break; len += n;
                    if (Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                }
                var first = Encoding.ASCII.GetString(buf, 0, len).Split("\r\n")[0].Split(' ');
                var method = first.Length > 0 ? first[0] : ""; var path = first.Length > 1 ? first[1] : "";
                var q = path.IndexOf('?'); if (q >= 0) path = path[..q];
                if ((method is "GET" or "HEAD") && path == urlPath && File.Exists(mapFile))
                {
                    var size = new FileInfo(mapFile).Length;
                    var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {size.ToString(CultureInfo.InvariantCulture)}\r\nAccept-Ranges: none\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                    if (method == "GET")
                    {
                        await using var fs = new FileStream(mapFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, true);
                        await fs.CopyToAsync(stream, 81920, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    var body = "Not found"; var head = $"HTTP/1.1 404 Not Found\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                }
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) { /* клиент оборвал соединение или таймаут — это нормально */ }
        }
    }

    public static bool PidFileAlive(string pidFile) => ReadPid(pidFile) is { } pid && IsProcessAlive(pid);

    public static int? ReadPid(string pidFile)
    {
        try { return File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim().Split(' ')[0], out var p) && p > 0 ? p : null; }
        catch (IOException) { return null; }
    }

    public static bool IsProcessAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (Exception) { return false; }
    }
}

/// <summary>Режим «хост карты» самого RustCompanion.exe: запускается отдельным процессом без окна (аргумент --map-host) и живёт, пока работает сервер.</summary>
public static class OwnServerHostMode
{
    public const string Flag = "--map-host";

    public static bool IsHostMode(string[] args) => args.Length > 0 && string.Equals(args[0], Flag, StringComparison.OrdinalIgnoreCase);

    public static string[] BuildArgs(string file, string urlPath, int port, string watchPidFile) =>
        new[] { Flag, "--file", file, "--path", urlPath, "--port", port.ToString(CultureInfo.InvariantCulture), "--watch", watchPidFile };

    public static void Run(string[] args)
    {
        string? Get(string key) { var i = Array.FindIndex(args, a => a.Equals(key, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var file = Get("--file"); var path = Get("--path"); var watch = Get("--watch");
        if (file is null || path is null || !int.TryParse(Get("--port"), out var port)) return;
        try { LocalMapHost.RunAsync(file, path, port, watch, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception) { /* порт занят или нет прав — процесс просто завершается, запуск сервера сообщит об ошибке сам */ }
    }
}
