using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace RustCompanion.Core.OwnServer;

public sealed record RconServerInfo(string Hostname, int Players, int MaxPlayers, int Queued, string? Map, int Uptime);

/// <summary>Минимальный клиент Rust WebRCON (ws://127.0.0.1:порт/пароль): команды сервера и сведения об игроках. Использует только System.Net.WebSockets.</summary>
public static class Rcon
{
    public static async Task<string?> ExecuteAsync(int port, string password, string command, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeout);
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/{Uri.EscapeDataString(password)}"), cts.Token).ConfigureAwait(false);
            var id = Random.Shared.Next(1000, 999999);
            var payload = JsonSerializer.Serialize(new { Identifier = id, Message = command, Name = "RustCompanion" });
            await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
            while (ws.State == WebSocketState.Open)
            {
                var text = await ReceiveAsync(ws, cts.Token).ConfigureAwait(false);
                if (text is null) break;
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("Identifier", out var i) && i.TryGetInt32(out var got) && got == id)
                    {
                        var msg = doc.RootElement.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : "";
                        try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                        return msg ?? "";
                    }
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or UriFormatException or System.Net.Http.HttpRequestException) { }
        return null;
    }

    private static async Task<string?> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16384]; using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (ms.Length > 4_000_000) return null;
        } while (!r.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static async Task<RconServerInfo?> GetInfoAsync(int port, string password, CancellationToken ct)
    {
        var json = await ExecuteAsync(port, password, "serverinfo", TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        return json is null ? null : ParseServerInfo(json);
    }

    public static RconServerInfo? ParseServerInfo(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json); var r = doc.RootElement;
            int I(string n) => r.TryGetProperty(n, out var v) && v.TryGetInt32(out var x) ? x : 0;
            return new RconServerInfo(r.TryGetProperty("Hostname", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() ?? "" : "", I("Players"), I("MaxPlayers"), I("Queued"),
                r.TryGetProperty("Map", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null, I("Uptime"));
        }
        catch (JsonException) { return null; }
    }
}
