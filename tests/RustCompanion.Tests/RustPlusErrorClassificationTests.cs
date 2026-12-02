using RustCompanion.Core.Data;
using RustCompanion.Core.Models;
using RustCompanion.Core.Net;
using RustCompanion.Core.RustPlus;
using RustCompanion.Core.Services;
using Xunit;

namespace RustCompanion.Tests;

public class RustPlusAuthClassificationTests
{
    [Theory]
    [InlineData("WebSocketException", "handshake failed, protocols: rustplus.auth.v1, YWJj and def")]
    [InlineData("WebSocketException", "Sec-WebSocket-Protocol: rustplus.auth.v1")]
    [InlineData("", "server did not select subprotocol RUSTPLUS.AUTH.V1")]
    [InlineData("timeout", "connect timed out (rustplus.auth)")]
    public void SubprotocolName_IsNotAnAuthRejection(string code, string message) => Assert.False(RpErrors.IsAuth(code, message));

    [Theory]
    [InlineData("", "Unauthorized")]
    [InlineData("", "HTTP 403 Forbidden")]
    [InlineData("", "invalid token")]
    [InlineData("", "player token rejected")]
    [InlineData("", "Authentication failed for rustplus.auth.v1")]      // реальное слово «authentication» по-прежнему распознаётся
    [InlineData("auth_error", "")]
    [InlineData("", "not authorized")]
    public void RealAuthFailures_AreStillRecognized(string code, string message) => Assert.True(RpErrors.IsAuth(code, message));
}

/// <summary>Токены не должны попадать ни в статус для пользователя, ни в журнал диагностики — при разных видах ошибок подключения и опроса.</summary>
public class RustPlusTokenLeakVariantsTests
{
    private static async Task<(string Status, RustPlusState State, IReadOnlyList<DiagnosticEntry> Log, string? InfoError)> RunAsync(string token, Func<string, RpResult> connect, Func<string, RpResult<RpServerInfo>>? info = null)
    {
        var diag = new DiagnosticsService();
        var db = new Database(TempDb.NewPath()); db.Initialize();
        var secrets = new MemorySecrets(); var servers = new PairedServerRepository(db, secrets);
        var srv = await servers.UpsertAsync("S", "1.2.3.4", 28082, 76561198000000000UL, 111, DateTimeOffset.UtcNow, rustPlusId: "7d3e1e42-1c9f-4f0e-a6a4-49b82f58de40");
        servers.SetCompanionToken(token);
        var gw = new FakeGateway { ConnectResult = connect(token) };
        if (info is not null) gw.Info = () => info(token);
        var settings = new SettingsProvider(); settings.Update(new AppSettings { RustPlusPollSeconds = 5 });
        var m = new RustPlusManager(() => gw, servers, new FakeClock(), new FakeNotifier(), settings, diag, async (t, ct) => await Task.Delay(Timeout.Infinite, ct));
        await m.ConnectAsync(srv.Id);
        Assert.True(await RpEnv.WaitFor(() => diag.Snapshot().Count > 0 && m.State is not (RustPlusState.Connecting or RustPlusState.Disconnected)), "менеджер не обработал ошибку вовремя");
        var res = (m.StatusMessage, m.State, diag.Snapshot(), m.Snapshot.InfoError);
        await m.DisconnectAsync();
        return res;
    }

    private static void AssertClean(string token, string status, IReadOnlyList<DiagnosticEntry> log)
    {
        foreach (var form in new[] { token, RustPlusRoutes.ToBase64Url(token), Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(token)) })
        {
            Assert.DoesNotContain(form, status);
            Assert.All(log, x => Assert.DoesNotContain(form, x.Message));
        }
    }

    [Fact]
    public async Task HandshakeFailure_QuotingProtocolAndToken_StaysReconnecting_AndIsMasked()
    {
        const string t = "tok-handshake-7766554433";
        var (status, state, log, _) = await RunAsync(t, tk => RpResult.Fail("WebSocketException", $"handshake failed, protocols: rustplus.auth.v1, {RustPlusRoutes.ToBase64Url(tk)} and {tk}"));
        Assert.Equal(RustPlusState.Reconnecting, state); Assert.StartsWith("Нет соединения", status);      // «auth» в названии субпротокола не делает ошибку отказом авторизации
        AssertClean(t, status, log);
    }

    [Fact]
    public async Task TimeoutQuotingToken_IsMasked()
    {
        const string t = "tok-timeout-1122334455";
        var (status, state, log, _) = await RunAsync(t, tk => RpResult.Fail("TimeoutException", $"connect timed out while using {tk}"));
        Assert.Equal(RustPlusState.Reconnecting, state); AssertClean(t, status, log);
    }

    [Fact]
    public async Task AuthRejection_QuotingToken_StopsRetries_AndIsMasked()
    {
        const string t = "tok-rejected-9988001122";
        var (status, state, log, _) = await RunAsync(t, tk => RpResult.Fail("WebSocketException", $"HTTP 401 Unauthorized for player token {tk}"));
        Assert.Equal(RustPlusState.AuthFailed, state); AssertClean(t, status, log);
    }

    [Fact]
    public async Task CompanionLoginRejected_QuotingToken_IsMasked()
    {
        const string t = "tok-companion-5544332211";
        var (status, _, log, _) = await RunAsync(t, tk => RpResult.Fail(RpErrors.CompanionLoginRejected, $"Facepunch отклонил токен {tk}"));
        AssertClean(t, status, log);
    }

    [Fact]
    public async Task DirectChannelRemoved_QuotingToken_IsMasked()
    {
        const string t = "tok-direct-3322110099";
        var (status, _, log, _) = await RunAsync(t, tk => RpResult.Fail(RpErrors.DirectRemoved, $"HTTP 418, повтор с токеном {tk}"));
        AssertClean(t, status, log);
    }

    [Fact]
    public async Task InfoRequestFailure_AfterConnect_QuotingToken_IsMasked()
    {
        const string t = "tok-info-6677889900";
        var (status, _, log, infoError) = await RunAsync(t, _ => RpResult.Success, tk => RpResult<RpServerInfo>.Fail("timeout", $"нет ответа getInfo для {tk}"));
        AssertClean(t, status, log);
        Assert.NotNull(infoError); Assert.DoesNotContain(t, infoError);                 // и в сохранённом тексте ошибки опроса
    }
}
