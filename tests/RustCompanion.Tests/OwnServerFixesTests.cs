using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using RustCompanion.Core.OwnServer;
using Xunit;

namespace RustCompanion.Tests;

internal static class OwnServerTestKit
{
    public static byte[] FakeExe(byte fill = 7) { var b = Enumerable.Repeat(fill, 60_000).ToArray(); b[0] = (byte)'M'; b[1] = (byte)'Z'; return b; }

    public static byte[] ZipBytes(string entryName, byte[] content)
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        { var e = z.CreateEntry(entryName); using var w = e.Open(); w.Write(content, 0, content.Length); }
        return ms.ToArray();
    }

    /// <summary>Полная «установка» для проверок запуска: exe, манифест с StateFlags=4, RustDedicated_Data и UnityPlayer.dll.</summary>
    public static void FullFakeInstall(OwnServerFixture f)
    {
        f.FakeInstall();
        File.WriteAllText(f.Paths.Manifest, "\"AppState\"\n{\n\t\"appid\"\t\t\"258550\"\n\t\"StateFlags\"\t\t\"4\"\n\t\"buildid\"\t\t\"123456\"\n}");
        Directory.CreateDirectory(Path.Combine(f.Paths.DedicatedServer, "RustDedicated_Data")); File.WriteAllText(Path.Combine(f.Paths.DedicatedServer, "UnityPlayer.dll"), "dll");
    }

    public static int FreeTcpPort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    /// <summary>Настоящий короткоживущий процесс с известным кодом выхода (3): подменяет «упавший сразу» RustDedicated.exe.</summary>
    public static Process QuickExit(int code = 3)
    {
        var psi = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", $"/c exit {code}") : new ProcessStartInfo("/bin/sh", $"-c \"exit {code}\"");
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        return Process.Start(psi)!;
    }

    public static (OwnServerRuntime Rt, OwnServerPaths Paths) Runtime(OwnServerFixture f, Func<ProcessStartInfo, Process?> starter, TimeSpan? early = null, int? gamePort = null)
    {
        var config = new OwnServerConfigStore(f.Paths);
        var s = config.Load() with { Port = gamePort ?? FreeTcpPort(), RconPort = FreeTcpPort(), MapHostPort = FreeTcpPort() };
        if (s.RconPort == s.Port || s.MapHostPort == s.Port || s.MapHostPort == s.RconPort) s = s with { RconPort = FreeTcpPort(), MapHostPort = FreeTcpPort() };
        config.Save(s);
        return (new OwnServerRuntime(f.Paths, config, new AdminRosterStore(f.Paths), new MapLibrary(f.Paths), starter, early ?? TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(300)), f.Paths);
    }
}

public class OwnServerInstallDetectionTests
{
    private static void Manifest(OwnServerFixture f, string flags) =>
        File.WriteAllText(f.Paths.Manifest, "\"AppState\"\n{\n\t\"appid\"\t\t\"258550\"\n\t\"StateFlags\"\t\t\"" + flags + "\"\n\t\"buildid\"\t\t\"1\"\n}");

    [Theory]
    [InlineData("4", true)] [InlineData("6", true)] [InlineData("1026", false)] [InlineData("1062", false)] [InlineData("0", false)]
    public void StateFlags_DecideWhetherTheServerIsInstalled(string flags, bool installed)
    {
        using var f = new OwnServerFixture(); f.FakeInstall(); Manifest(f, flags);
        Assert.Equal(installed, f.Paths.IsInstalled); Assert.Equal(int.Parse(flags), f.Paths.ManifestStateFlags);
        Assert.Equal(!installed, f.Paths.HasPartialInstall);                 // прерванная установка: файлы есть, но полностью не установлено
    }

    [Fact]
    public void ManifestWithoutStateFlags_IsStillTreatedAsInstalled_ForCompatibility()
    {
        using var f = new OwnServerFixture(); f.FakeInstall();
        Assert.True(f.Paths.IsInstalled); Assert.Null(f.Paths.ManifestStateFlags); Assert.False(f.Paths.HasPartialInstall);
    }

    [Fact]
    public void NothingOrOnlyManifest_IsNotInstalled_AndOnlyTheLatterIsPartial()
    {
        using var f = new OwnServerFixture();
        Assert.False(f.Paths.IsInstalled); Assert.False(f.Paths.HasPartialInstall);
        Directory.CreateDirectory(Path.GetDirectoryName(f.Paths.Manifest)!); Manifest(f, "1026");
        Assert.False(f.Paths.IsInstalled); Assert.True(f.Paths.HasPartialInstall);
    }

    [Fact]
    public void Preflight_ExplainsEveryMissingPiece_AndPassesOnACompleteInstall()
    {
        using var f = new OwnServerFixture();
        Assert.Contains("не найден", StartupPreflight.Check(f.Paths)!);
        f.FakeInstall(); Manifest(f, "1026");
        Assert.Contains("не завершена", StartupPreflight.Check(f.Paths)!);
        Manifest(f, "4");
        Assert.Contains("неполные", StartupPreflight.Check(f.Paths)!);
        OwnServerTestKit.FullFakeInstall(f);
        Assert.Null(StartupPreflight.Check(f.Paths));
    }
}

public class OwnServerRootTests
{
    [Fact]
    public void AsciiProfile_KeepsLocalAppData() =>
        Assert.Equal(@"C:\Users\Ivan\AppData\Local\RustCompanion", OwnServerPaths.ResolveRoot(@"C:\Users\Ivan\AppData\Local\RustCompanion", @"C:\ProgramData"));

    [Fact]
    public void NonAsciiProfile_UsesProgramData_AndCopiesExistingDataWithoutDeletingTheSource()
    {
        using var f = new OwnServerFixture();
        if (!OwnServerPaths.IsAscii(f.Temp)) return;                                     // нужен ASCII-путь для «ProgramData»
        var local = Path.Combine(f.Temp, "Иван", "RustCompanion"); var common = Path.Combine(f.Temp, "common");
        Directory.CreateDirectory(Path.Combine(local, "Server", "Config")); Directory.CreateDirectory(Path.Combine(local, "Server", "Maps")); Directory.CreateDirectory(Path.Combine(local, "Server", "DedicatedServer"));
        File.WriteAllText(Path.Combine(local, "Server", "Config", "admins.json"), "[]"); File.WriteAllText(Path.Combine(local, "Server", "Maps", "a.map"), "map");
        File.WriteAllText(Path.Combine(local, "Server", "DedicatedServer", "big.bin"), "x");
        var root = OwnServerPaths.ResolveRoot(local, common);
        Assert.Equal(Path.Combine(common, "RustCompanion"), root);
        Assert.True(File.Exists(Path.Combine(root, "Server", "Config", "admins.json"))); Assert.True(File.Exists(Path.Combine(root, "Server", "Maps", "a.map")));
        Assert.False(Directory.Exists(Path.Combine(root, "Server", "DedicatedServer")));      // тяжёлые файлы сервера не переносятся
        Assert.True(File.Exists(Path.Combine(local, "Server", "Config", "admins.json")));     // исходные файлы остаются
        File.WriteAllText(Path.Combine(root, "Server", "Config", "admins.json"), "[changed]");
        OwnServerPaths.ResolveRoot(local, common);                                           // повторный вызов ничего не перезаписывает
        Assert.Equal("[changed]", File.ReadAllText(Path.Combine(root, "Server", "Config", "admins.json")));
    }

    [Fact]
    public void NonAsciiEverywhere_FallsBackToLocalAppData() =>
        Assert.Equal(@"C:\Users\Иван\AppData\Local\RustCompanion", OwnServerPaths.ResolveRoot(@"C:\Users\Иван\AppData\Local\RustCompanion", @"D:\Данные"));
}

public class OwnServerLaunchFixesTests
{
    [Fact]
    public void MapFileUrl_IsAnEncodedFileUrl_ThatRoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), "My Maps", "карта 1.map");
        var url = ServerLaunchBuilder.MapFileUrl(path);
        Assert.StartsWith("file:///", url); Assert.DoesNotContain(" ", url);
        Assert.Equal(Path.GetFullPath(path), new Uri(url).LocalPath);
    }

    [Fact]
    public void FileUrlLaunch_UsesLevelUrl_WithoutWorldParameters_AndWithoutServerIp()
    {
        var a = ServerLaunchBuilder.BuildArguments(new OwnServerSettings { RconPassword = "pw", Port = 28015 }, "r.log", "file:///C:/RustCompanion/Server/Maps/m.map");
        Assert.Contains("+server.levelurl \"file:///C:/RustCompanion/Server/Maps/m.map\"", a);
        Assert.DoesNotContain("worldsize", a); Assert.DoesNotContain("+server.seed", a); Assert.DoesNotContain("Procedural", a);
        Assert.DoesNotContain("+server.ip", a); Assert.DoesNotContain("-nographics", a); Assert.Contains("-batchmode", a);
        Assert.Contains("+rcon.ip 127.0.0.1", a); Assert.Contains("+rcon.web 1", a);
    }

    [Fact]
    public void MaskSecrets_HidesTheRconPassword()
    {
        var masked = ServerLaunchBuilder.MaskSecrets(ServerLaunchBuilder.BuildArguments(new OwnServerSettings { RconPassword = "topsecret123" }, "r.log", (string?)null));
        Assert.DoesNotContain("topsecret123", masked); Assert.Contains("+rcon.password \"***\"", masked);
    }
}

public class StartupDiagnosisTests
{
    private static readonly OwnServerSettings S = new() { Port = 28015 };

    [Theory]
    [InlineData(-1073741515, "Visual C++")]
    [InlineData(-1073741701, "повреждён")]
    [InlineData(-1073741819, "0xC0000005")]
    [InlineData(-1073741502, "инициализировать")]
    public void WindowsExitCodes_AreExplained(int code, string expected) => Assert.Contains(expected, StartupDiagnosis.Analyze(code, Array.Empty<string>(), S));

    [Theory]
    [InlineData("SocketException: Only one usage of each socket address (protocol/network address/port) is normally permitted", "порт уже занят")]
    [InlineData("OutOfMemoryException: Out of memory", "оперативной памяти")]
    [InlineData("Failed to download map from levelurl", "карту")]
    [InlineData("System.UnauthorizedAccessException: Access to the path 'C:\\x' is denied.", "нет прав")]
    [InlineData("SteamAPI_Init() failed", "Steam")]
    [InlineData("Could not load file or assembly 'Facepunch.Steamworks'", "библиотеку")]
    [InlineData("Crash!!! Unhandled Exception", "аварийно")]
    public void LogLines_ExplainTheLikelyCause(string line, string expected) =>
        Assert.Contains(expected, StartupDiagnosis.Analyze(1, new[] { "Loading...", line }, S), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Message_ContainsExitCode_AndLastLogLines()
    {
        var m = StartupDiagnosis.Analyze(3, new[] { "one", "two", "three", "four" }, S);
        Assert.Contains("код 3", m); Assert.Contains("two | three | four", m); Assert.DoesNotContain("one", m);
    }

    [Fact]
    public void EmptyLog_IsReportedAsExitedBeforeLogging()
    {
        var m = StartupDiagnosis.Analyze(null, Array.Empty<string>(), S);
        Assert.Contains("Журнал пуст", m); Assert.Contains("Visual C++", m);
    }

    [Theory]
    [InlineData(2, "не найден")] [InlineData(5, "отказала в доступе")] [InlineData(193, "не является корректным")] [InlineData(225, "Антивирус")]
    [InlineData(740, "администратора")] [InlineData(1260, "политикой")] [InlineData(1234, "код 1234")]
    public void Win32StartErrors_AreExplained(int native, string expected) => Assert.Contains(expected, StartupDiagnosis.DescribeStartError(new Win32Exception(native)));
}

public class OwnServerRuntimeStartTests
{
    private static string LogPathFrom(ProcessStartInfo psi) => Regex.Match(psi.Arguments, "-logfile \"([^\"]+)\"").Groups[1].Value;

    [Fact]
    public async Task ServerThatDiesAtOnce_IsReportedWithTheCauseFromItsLog_AndNoStalePid()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        var (rt, paths) = OwnServerTestKit.Runtime(f, psi =>
        {
            File.WriteAllText(LogPathFrom(psi), "Initializing\nSocketException: Only one usage of each socket address\n");
            return OwnServerTestKit.QuickExit(3);
        });
        var states = new List<ServerState>(); rt.StatusChanged += st => states.Add(st.State);
        var err = await rt.StartAsync();
        Assert.NotNull(err); Assert.Contains("код 3", err); Assert.Contains("порт уже занят", err);
        Assert.Equal(ServerState.Error, rt.Status.State); Assert.Contains(ServerState.Starting, states);
        Assert.False(File.Exists(paths.PidFile)); Assert.True(File.ReadAllText(paths.CompanionLog).Contains("код 3"));   // причина записана в журнал программы
        rt.Dispose();
    }

    [Fact]
    public async Task StartCommand_UsesTheProvenArguments_WorkingDirectory_AndMasksThePasswordInTheLog()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        ProcessStartInfo? seen = null;
        var (rt, paths) = OwnServerTestKit.Runtime(f, psi => { seen = psi; return OwnServerTestKit.QuickExit(0); });
        await rt.StartAsync();
        Assert.NotNull(seen); Assert.Equal(paths.RustExe, seen!.FileName); Assert.Equal(paths.DedicatedServer, seen.WorkingDirectory);
        Assert.Contains("-batchmode", seen.Arguments); Assert.Contains("+server.level \"Procedural Map\"", seen.Arguments); Assert.DoesNotContain("-nographics", seen.Arguments);
        var password = new OwnServerConfigStore(paths).Load().RconPassword;
        Assert.Contains(password, seen.Arguments);                                       // серверу пароль передаётся
        var log = File.ReadAllText(paths.CompanionLog);
        Assert.DoesNotContain(password, log); Assert.Contains("+rcon.password \"***\"", log);   // а в журнал программы — нет
        rt.Dispose();
    }

    [Fact]
    public async Task CustomMap_IsPassedAsAFileUrl_ToTheServer()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        var entry = await new MapLibrary(f.Paths).ImportAsync(f.MakeMapFile("island.map", 7000, 9));
        ProcessStartInfo? seen = null;
        var (rt, paths) = OwnServerTestKit.Runtime(f, psi => { seen = psi; return OwnServerTestKit.QuickExit(0); });
        var cfg = new OwnServerConfigStore(paths); cfg.Save(cfg.Load() with { ActiveMapId = entry.Id });
        await rt.StartAsync();
        Assert.Contains("+server.levelurl \"file:///", seen!.Arguments); Assert.Contains(".map\"", seen.Arguments); Assert.DoesNotContain("worldsize", seen.Arguments);
        Assert.Null(LocalMapHost_Pid(paths));                                            // отдельный процесс раздачи карты в локальном режиме не запускается
        rt.Dispose();
    }
    private static int? LocalMapHost_Pid(OwnServerPaths p) => LocalMapHost.ReadPid(p.HostPidFile);

    [Fact]
    public async Task WindowsRefusesToStartTheProcess_IsExplained()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        var (rt, _) = OwnServerTestKit.Runtime(f, _ => throw new Win32Exception(5));
        var err = await rt.StartAsync();
        Assert.Contains("отказала в доступе", err); Assert.Equal(ServerState.Error, rt.Status.State);
        rt.Dispose();
    }

    [Fact]
    public async Task NullProcess_IsReported()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        var (rt, _) = OwnServerTestKit.Runtime(f, _ => null);
        Assert.Contains("Не удалось запустить", await rt.StartAsync()); rt.Dispose();
    }

    [Fact]
    public async Task InterruptedInstall_BlocksStart_WithAClearMessage()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        File.WriteAllText(f.Paths.Manifest, "\"AppState\"\n{\n\t\"StateFlags\"\t\t\"1026\"\n}");
        var called = false;
        var (rt, _) = OwnServerTestKit.Runtime(f, _ => { called = true; return null; });
        var err = await rt.StartAsync();
        Assert.Contains("не завершена", err); Assert.False(called); rt.Dispose();
    }

    [Fact]
    public async Task BusyGamePort_IsReportedByNumber_AndTheProcessIsNotStarted()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var busy = ((IPEndPoint)l.LocalEndpoint).Port;
        try
        {
            var called = false;
            var (rt, _) = OwnServerTestKit.Runtime(f, _ => { called = true; return null; }, gamePort: busy);
            var err = await rt.StartAsync();
            Assert.Contains($"Порт {busy}", err); Assert.False(called); rt.Dispose();
        }
        finally { l.Stop(); }
    }

    [Fact]
    public async Task RunningProcess_GetsAPidFileWithStartTime_AndStopNeverKillsAForeignProcess()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        var self = Process.GetCurrentProcess();                                          // «живой» процесс, но не RustDedicated
        var (rt, paths) = OwnServerTestKit.Runtime(f, _ => self, early: TimeSpan.FromMilliseconds(300));
        Assert.Null(await rt.StartAsync());
        Assert.Equal(ServerState.Starting, rt.Status.State);
        var parts = File.ReadAllText(paths.PidFile).Split(' ');
        Assert.Equal(self.Id, int.Parse(parts[0])); Assert.True(long.Parse(parts[1]) > 0);   // PID и время старта
        await rt.StopAsync();                                                            // чужой процесс (имя не RustDedicated) не трогаем
        Assert.Equal(ServerState.Stopped, rt.Status.State); Assert.False(File.Exists(paths.PidFile)); Assert.False(self.HasExited);
        rt.Dispose();
    }

    [Fact]
    public async Task Stop_WithNothingRunning_JustReportsStopped()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        var (rt, _) = OwnServerTestKit.Runtime(f, _ => null);
        await rt.StopAsync(); Assert.Equal(ServerState.Stopped, rt.Status.State); rt.Dispose();
    }

    [Fact]
    public async Task RestartAfterACrash_StartsAgain_AndFailsCleanlyTwice()
    {
        using var f = new OwnServerFixture(); OwnServerTestKit.FullFakeInstall(f);
        var starts = 0;
        var (rt, _) = OwnServerTestKit.Runtime(f, _ => { starts++; return OwnServerTestKit.QuickExit(1); });
        Assert.Contains("код 1", await rt.StartAsync()); Assert.Contains("код 1", await rt.RestartAsync());
        Assert.Equal(2, starts); Assert.Equal(ServerState.Error, rt.Status.State); rt.Dispose();
    }
}

public class SteamCmdDownloadFixesTests
{
    private static readonly byte[] Zip = OwnServerTestKit.ZipBytes("steamcmd.exe", OwnServerTestKit.FakeExe());

    private sealed class Stub : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = new(); public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Requests.Add(r); return Task.FromResult(Respond(r)); }
    }

    /// <summary>Поток, который отдаёт первые cutAt байт, а затем либо рвёт соединение, либо «зависает» до отмены.</summary>
    private sealed class CutStream : Stream
    {
        private readonly byte[] _data; private readonly int _cutAt; private readonly bool _block; private int _pos;
        public CutStream(byte[] data, int cutAt, bool block) { _data = data; _cutAt = cutAt; _block = block; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { } public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos >= _cutAt) { if (_block) await Task.Delay(Timeout.Infinite, ct); throw new IOException("connection reset"); }
            var n = Math.Min(Math.Min(buffer.Length, 4096), _cutAt - _pos);
            _data.AsSpan(_pos, n).CopyTo(buffer.Span); _pos += n; return n;
        }
    }

    private static OwnServerPaths Fresh(OwnServerFixture f, string name) { var p = new OwnServerPaths(Path.Combine(f.Temp, name, "RustCompanion")); p.EnsureFolders(); return p; }
    private static HttpResponseMessage Cut(int at, bool block) { var c = new StreamContent(new CutStream(Zip, at, block)); c.Headers.ContentLength = Zip.Length; return new HttpResponseMessage(HttpStatusCode.OK) { Content = c }; }

    [Fact]
    public async Task InterruptedDownload_KeepsThePartialFile_AndTheNextAttemptResumesWithRange()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "resume"); var stub = new Stub(); var cut = Zip.Length / 2;
        stub.Respond = r =>
        {
            if (r.RequestUri!.Host.Contains("steamcdn-a")) return Cut(cut, block: false);
            var from = r.Headers.Range!.Ranges.First().From!.Value;
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Zip[(int)from..]) };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, Zip.Length - 1, Zip.Length);
            return resp;
        };
        var svc = new SteamCmdService(paths, new HttpClient(stub), TimeSpan.Zero);
        await svc.EnsureSteamCmdAsync(null, default);
        Assert.Equal(2, stub.Requests.Count); Assert.Null(stub.Requests[0].Headers.Range);
        Assert.Equal((long?)cut, stub.Requests[1].Headers.Range!.Ranges.First().From);          // докачка с того байта, на котором оборвалось
        Assert.True(File.Exists(paths.SteamCmdExe)); Assert.Equal(0L, svc.PartialBytes);   // частичный файл удалён только после успеха
    }

    [Fact]
    public async Task Cancel_KeepsThePartialZip_ForResuming()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "cancel"); var stub = new Stub { Respond = _ => Cut(5000, block: true) };
        var svc = new SteamCmdService(paths, new HttpClient(stub), TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        var task = svc.EnsureSteamCmdAsync(null, cts.Token);
        await Task.Delay(700); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(5000L, svc.PartialBytes);                                            // регрессия: раньше временный ZIP удалялся при отмене
        Assert.False(File.Exists(paths.SteamCmdExe));
    }

    [Fact]
    public async Task ACompleteZipLeftByAnEarlierRun_IsExtractedWithoutDownloading()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "left"); var stub = new Stub();
        Directory.CreateDirectory(paths.SteamCmd); File.WriteAllBytes(Path.Combine(paths.SteamCmd, "steamcmd.zip.part"), Zip);
        await new SteamCmdService(paths, new HttpClient(stub), TimeSpan.Zero).EnsureSteamCmdAsync(null, default);
        Assert.Empty(stub.Requests); Assert.True(File.Exists(paths.SteamCmdExe));
    }

    [Fact]
    public async Task HtmlInsteadOfZip_IsRejected_WithAnExplanation()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "html"); var stub = new Stub { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>login</html>", Encoding.UTF8, "text/html") } };
        var svc = new SteamCmdService(paths, new HttpClient(stub), TimeSpan.Zero);
        var ex = await Assert.ThrowsAsync<IOException>(() => svc.EnsureSteamCmdAsync(null, default));
        Assert.Contains("HTML", ex.Message); Assert.Equal(3, stub.Requests.Count); Assert.Equal(0L, svc.PartialBytes);
    }

    [Theory]
    [InlineData("http://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip")]       // понижение до HTTP
    [InlineData("https://evil.example.com/steamcmd.zip")]                              // посторонний хост
    public async Task RedirectToInsecureOrForeignHost_IsRefused(string finalUrl)
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "redirect" + Math.Abs(finalUrl.GetHashCode()));
        var stub = new Stub { Respond = r => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip), RequestMessage = new HttpRequestMessage(HttpMethod.Get, finalUrl) } };
        var ex = await Assert.ThrowsAsync<IOException>(() => new SteamCmdService(paths, new HttpClient(stub), TimeSpan.Zero).EnsureSteamCmdAsync(null, default));
        Assert.Contains("небезопасный или посторонний адрес", ex.Message); Assert.False(File.Exists(paths.SteamCmdExe));
    }

    [Fact]
    public async Task CorruptArchive_IsDeleted_AndReportedOnEveryMirror()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "corrupt"); var stub = new Stub { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("PK-not-really-a-zip")) } };
        var svc = new SteamCmdService(paths, new HttpClient(stub), TimeSpan.Zero);
        var ex = await Assert.ThrowsAsync<IOException>(() => svc.EnsureSteamCmdAsync(null, default));
        Assert.Equal(0L, svc.PartialBytes); Assert.Equal(3, stub.Requests.Count); Assert.Contains("steamcdn-a.akamaihd.net", ex.Message);
    }

    [Fact]
    public void SteamCmdExe_MustBeARealProgram()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "exe"); var svc = new SteamCmdService(paths);
        var tiny = Path.Combine(f.Temp, "tiny.zip"); File.WriteAllBytes(tiny, OwnServerTestKit.ZipBytes("steamcmd.exe", new byte[100]));
        Assert.Throws<InvalidDataException>(() => svc.ExtractSteamCmdZip(tiny)); Assert.False(File.Exists(paths.SteamCmdExe));
        var notExe = Path.Combine(f.Temp, "notexe.zip"); File.WriteAllBytes(notExe, OwnServerTestKit.ZipBytes("steamcmd.exe", Enumerable.Repeat((byte)'x', 60_000).ToArray()));
        Assert.Throws<InvalidDataException>(() => svc.ExtractSteamCmdZip(notExe)); Assert.False(File.Exists(paths.SteamCmdExe));
        var good = Path.Combine(f.Temp, "good.zip"); File.WriteAllBytes(good, Zip); svc.ExtractSteamCmdZip(good); Assert.True(File.Exists(paths.SteamCmdExe));
    }

    [Fact]
    public void FirstRunMarker_IsDetected()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "init"); var svc = new SteamCmdService(paths);
        Assert.False(svc.IsSteamCmdInitialized);
        Directory.CreateDirectory(Path.Combine(paths.SteamCmd, "package")); Assert.True(svc.IsSteamCmdInitialized);
    }

    [Fact]
    public void ConsoleLogLines_WithTimestamps_AreParsed()
    {
        Assert.Equal("Update state (0x61) downloading, progress: 50.00 (1 / 2)", SteamCmdService.StripLogTimestamp("[2026-12-01 10:20:30] Update state (0x61) downloading, progress: 50.00 (1 / 2)"));
        var p = SteamCmdService.ParseLine("[2026-12-01 10:20:30] Update state (0x61) downloading, progress: 50.00 (1 / 2)")!;
        Assert.Equal("Загрузка", p.Phase); Assert.Equal(50.0, p.Percent!.Value, 2);
        Assert.Equal("Готово", SteamCmdService.ParseLine("[2026-12-01 11:00:00] Success! App '258550' fully installed.")!.Phase);
    }

    [Fact]
    public void ManifestProgress_IsReadFromBytes()
    {
        using var f = new OwnServerFixture(); var m = Path.Combine(f.Temp, "m.acf");
        File.WriteAllText(m, "\"AppState\"\n{\n\t\"BytesToDownload\"\t\t\"2000\"\n\t\"BytesDownloaded\"\t\t\"500\"\n}");
        Assert.Equal(25.0, SteamCmdService.ReadManifestProgress(m)!.Value, 2);
        File.WriteAllText(m, "\"AppState\"\n{\n}"); Assert.Null(SteamCmdService.ReadManifestProgress(m)); Assert.Null(SteamCmdService.ReadManifestProgress(Path.Combine(f.Temp, "none.acf")));
    }

    [Fact]
    public async Task UnrunnableSteamCmd_GivesAFailureResult_NotACrash()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "bad");
        Directory.CreateDirectory(paths.SteamCmd); File.WriteAllText(paths.SteamCmdExe, "this is not an executable");
        var r = await new SteamCmdService(paths, new HttpClient(new Stub()), TimeSpan.Zero).InstallOrUpdateAsync(false, null, default);
        Assert.Equal(SteamCmdOutcome.Failed, r.Outcome); Assert.False(string.IsNullOrWhiteSpace(r.Message)); Assert.False(paths.IsInstalled);
    }

    [Fact]
    public async Task CancelledBeforeStart_ReportsCancelled()
    {
        using var f = new OwnServerFixture(); var paths = Fresh(f, "precancel");
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var r = await new SteamCmdService(paths, new HttpClient(new Stub()), TimeSpan.Zero).InstallOrUpdateAsync(false, null, cts.Token);
        Assert.True(r.Outcome is SteamCmdOutcome.Cancelled or SteamCmdOutcome.Failed);   // Failed — только если на диске меньше 15 ГБ (проверка места идёт первой)
    }
}
