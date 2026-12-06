using System.Net.Sockets;
using System.Text;
using RustCompanion.Core.OwnServer;
using Xunit;

namespace RustCompanion.Tests;

public sealed class OwnServerFixture : IDisposable
{
    public readonly string Temp = Directory.CreateTempSubdirectory("rc-own-").FullName;
    public OwnServerPaths Paths { get; }
    public OwnServerFixture() { Paths = new OwnServerPaths(Path.Combine(Temp, "RustCompanion")); Paths.EnsureFolders(); }
    public void Dispose() { try { Directory.Delete(Temp, true); } catch (IOException) { } }
    public string MakeMapFile(string name = "test.map", int size = 5000, byte fill = 7) { var f = Path.Combine(Temp, name); File.WriteAllBytes(f, Enumerable.Repeat(fill, size).ToArray()); return f; }
    public void FakeInstall()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Paths.Manifest)!);
        File.WriteAllText(Paths.RustExe, "exe"); File.WriteAllText(Paths.Manifest, "\"AppState\" { \"buildid\" \"123456\" }");
        Directory.CreateDirectory(Path.Combine(Paths.DedicatedServer, "server", "rustcompanion", "cfg")); File.WriteAllText(Path.Combine(Paths.DedicatedServer, "server", "rustcompanion", "save.sav"), "world");
        Directory.CreateDirectory(Paths.SteamCmd); File.WriteAllText(Paths.SteamCmdExe, "steamcmd");
    }
}

public class OwnServerPathsTests : IClassFixture<OwnServerFixture>
{
    private readonly OwnServerFixture _f; public OwnServerPathsTests(OwnServerFixture f) { _f = f; }

    [Fact]
    public void Layout_FollowsRustCompanionServerDedicatedServer()
    {
        Assert.EndsWith(Path.Combine("RustCompanion", "Server", "DedicatedServer"), _f.Paths.DedicatedServer);
        Assert.Equal(Path.Combine(_f.Paths.Root, "Maps"), _f.Paths.Maps);
    }

    [Fact]
    public void OnlyDedicatedServerAndSteamCmd_AreDeletable()
    {
        Assert.True(_f.Paths.IsDeletable(_f.Paths.DedicatedServer));
        Assert.True(_f.Paths.IsDeletable(_f.Paths.SteamCmd));
        foreach (var bad in new[] { _f.Paths.Root, _f.Paths.Maps, _f.Paths.Config, _f.Paths.Backups, _f.Paths.DataRoot, _f.Temp, Path.GetPathRoot(_f.Temp)!, "", _f.Paths.DedicatedServer + @"\..\Maps", Path.Combine(_f.Paths.DedicatedServer, "server") })
            Assert.False(_f.Paths.IsDeletable(bad), bad);
    }

    [Fact]
    public void RootWithOtherName_IsNotDeletable()
    {
        var other = new OwnServerPaths(Path.Combine(_f.Temp, "SomethingElse"));
        Assert.False(other.IsDeletable(other.DedicatedServer));
    }
}

public class OwnServerSettingsTests : IClassFixture<OwnServerFixture>
{
    private readonly OwnServerFixture _f; public OwnServerSettingsTests(OwnServerFixture f) { _f = f; }

    [Fact]
    public void Defaults_AreValid_AndFirstLoadCreatesPasswordAndPersists()
    {
        var store = new OwnServerConfigStore(_f.Paths);
        var s = store.Load();
        Assert.NotEmpty(s.RconPassword); Assert.Empty(OwnServerSettingsRules.Validate(s));
        var again = store.Load(); Assert.Equal(s.RconPassword, again.RconPassword);
        store.Save(s with { Name = "Мой сервер", Port = 30000, MaxPlayers = 25, Mode = PlayMode.Local });
        var r = new OwnServerConfigStore(_f.Paths).Load();
        Assert.Equal("Мой сервер", r.Name); Assert.Equal(30000, r.Port); Assert.Equal(25, r.MaxPlayers);
    }

    [Fact]
    public void Validation_RejectsBadValues()
    {
        var ok = new OwnServerSettings { RconPassword = "x" };
        Assert.NotEmpty(OwnServerSettingsRules.Validate(ok with { Port = 80 }));
        Assert.NotEmpty(OwnServerSettingsRules.Validate(ok with { Name = "bad\"name" }));
        Assert.NotEmpty(OwnServerSettingsRules.Validate(ok with { RconPort = ok.Port }));
        Assert.NotEmpty(OwnServerSettingsRules.Validate(ok with { MaxPlayers = 0 }));
        Assert.NotEmpty(OwnServerSettingsRules.Validate(ok with { Identity = "../evil" }));
        Assert.NotEmpty(OwnServerSettingsRules.Validate(ok with { WorldSize = 100 }));
    }
}

public class OwnServerAdminTests : IClassFixture<OwnServerFixture>
{
    private readonly OwnServerFixture _f; public OwnServerAdminTests(OwnServerFixture f) { _f = f; }
    private const string A = "76561198012345678", B = "76561197960265729";

    [Theory]
    [InlineData("76561198012345678", true)]
    [InlineData("7656119801234567", false)]
    [InlineData("76561198012345678x", false)]
    [InlineData("12345678901234567", false)]
    [InlineData("", false)]
    public void SteamId64_IsValidated(string id, bool ok) => Assert.Equal(ok, SteamId64.IsValid(id));

    [Fact]
    public void AddRemoveAndRoles_Work()
    {
        var list = new List<AdminEntry>();
        Assert.NotNull(AdminRosterStore.Add(list, "bad", AdminRole.Admin, "x"));
        Assert.Null(AdminRosterStore.Add(list, A, AdminRole.Owner, "Boss"));
        Assert.Null(AdminRosterStore.Add(list, B, AdminRole.Moderator, "Helper"));
        Assert.Null(AdminRosterStore.Add(list, A, AdminRole.Admin, ""));                 // повтор обновляет роль и сохраняет имя
        Assert.Equal(2, list.Count); Assert.Equal(AdminRole.Admin, list[0].Role); Assert.Equal("Boss", list[0].Name);
        Assert.True(AdminRosterStore.SetRole(list, B, AdminRole.Owner)); Assert.Equal(AdminRole.Owner, list[1].Role);
        Assert.True(AdminRosterStore.Remove(list, A)); Assert.False(AdminRosterStore.Remove(list, A)); Assert.Single(list);
    }

    [Fact]
    public void UsersCfg_UsesStandardOwnerIdAndModeratorId_AndEscapesNames()
    {
        var cfg = UsersCfg.Render(new[] { new AdminEntry(A, AdminRole.Owner, "Bo\"ss\n"), new AdminEntry(B, AdminRole.Moderator, ""), new AdminEntry(A.Replace('8', '9'), AdminRole.Admin, "Adm"), new AdminEntry("bad", AdminRole.Owner, "x") });
        Assert.Contains("ownerid " + A + " \"Boss\" \"Owner\"", cfg);
        Assert.Contains("moderatorid " + B + " \"" + B + "\" \"Moderator\"", cfg);
        Assert.Contains("ownerid " + A.Replace('8', '9') + " \"Adm\" \"Admin\"", cfg);
        Assert.DoesNotContain("bad", cfg);
    }

    [Fact]
    public void Roster_SurvivesRestart_AndServerDeletion_AndUsersCfgIsWritten()
    {
        _f.FakeInstall();
        var store = new AdminRosterStore(_f.Paths);
        store.Save(new[] { new AdminEntry(A, AdminRole.Owner, "Boss") });
        var file = UsersCfg.Write(_f.Paths, "rustcompanion", store.Load());
        Assert.True(File.Exists(file)); Assert.EndsWith(Path.Combine("cfg", "users.cfg"), file);
        Directory.Delete(_f.Paths.DedicatedServer, true);                                  // сервер удалён
        var again = new AdminRosterStore(new OwnServerPaths(_f.Paths.DataRoot)).Load();     // «новый запуск программы»
        Assert.Equal(A, Assert.Single(again).SteamId);
    }
}

public class OwnServerMapTests : IClassFixture<OwnServerFixture>
{
    private readonly OwnServerFixture _f; public OwnServerMapTests(OwnServerFixture f) { _f = f; }

    [Fact]
    public void Validator_RejectsMissingWrongExtensionTinyAndEmptyContent()
    {
        Assert.NotNull(MapValidator.Validate(Path.Combine(_f.Temp, "nope.map")));
        var txt = Path.Combine(_f.Temp, "a.txt"); File.WriteAllBytes(txt, new byte[5000]); Assert.NotNull(MapValidator.Validate(txt));
        Assert.NotNull(MapValidator.Validate(_f.MakeMapFile("tiny.map", 10)));
        Assert.NotNull(MapValidator.Validate(_f.MakeMapFile("zero.map", 5000, 0)));
        Assert.Null(MapValidator.Validate(_f.MakeMapFile("ok.map", 5000, 3)));
    }

    [Fact]
    public async Task Import_CopiesIntoMaps_SavesInfo_AndDoesNotDuplicateSameContent()
    {
        var lib = new MapLibrary(_f.Paths);
        var src = _f.MakeMapFile("My Island!.map", 6000, 9);
        var e = await lib.ImportAsync(src);
        Assert.True(File.Exists(lib.FilePath(e))); Assert.StartsWith(_f.Paths.Maps, lib.FilePath(e));
        Assert.Equal(6000, e.Size); Assert.Equal("My Island!", e.DisplayName); Assert.DoesNotContain(" ", e.FileName);
        var again = await new MapLibrary(_f.Paths).ImportAsync(src);                       // ещё раз после «перезапуска»
        Assert.Equal(e.Id, again.Id); Assert.Single(new MapLibrary(_f.Paths).List().Where(m => m.Sha256 == e.Sha256));
        await Assert.ThrowsAsync<InvalidDataException>(() => lib.ImportAsync(Path.Combine(_f.Temp, "missing.map")));
    }

    [Fact]
    public async Task LevelUrl_PointsToLocalHost_AndHostServesExactlyThatFile()
    {
        var lib = new MapLibrary(_f.Paths); var e = await lib.ImportAsync(_f.MakeMapFile("host.map", 7000, 5));
        var s = new OwnServerSettings { MapHostPort = 28090 };
        var url = ServerLaunchBuilder.MapUrl(s, e);
        Assert.StartsWith("http://127.0.0.1:28090/maps/", url); Assert.EndsWith(".map", url);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tcs = new TaskCompletionSource<int>();
        var host = LocalMapHost.RunAsync(lib.FilePath(e), ServerLaunchBuilder.MapUrlPath(e), 0, null, cts.Token, p => tcs.TrySetResult(p));
        var port = await tcs.Task;
        using var http = new HttpClient();
        var bytes = await http.GetByteArrayAsync($"http://127.0.0.1:{port}{ServerLaunchBuilder.MapUrlPath(e)}", cts.Token);
        Assert.Equal(File.ReadAllBytes(lib.FilePath(e)), bytes);
        var notFound = await http.GetAsync($"http://127.0.0.1:{port}/maps/other.map", cts.Token);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, notFound.StatusCode);
        var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"http://127.0.0.1:{port}{ServerLaunchBuilder.MapUrlPath(e)}"), cts.Token);
        Assert.Equal(7000, head.Content.Headers.ContentLength);
        cts.Cancel(); await host;
    }
}

public class OwnServerLaunchTests
{
    [Fact]
    public void ProceduralLaunch_MatchesTheWorkingPack_Ports_AndWorldParameters()
    {
        var s = new OwnServerSettings { Name = "Мой", Port = 28015, RconPort = 28016, RconPassword = "pw", MaxPlayers = 12, WorldSize = 3500, Seed = 777 };
        var a = ServerLaunchBuilder.BuildArguments(s, @"C:\logs\r.log", (string?)null);
        Assert.Contains("-batchmode", a); Assert.Contains("-logfile \"C:\\logs\\r.log\"", a);
        Assert.DoesNotContain("-nographics", a); Assert.DoesNotContain("+server.ip", a);          // рабочий комплект START_SERVER.bat их не использует
        Assert.Contains("+server.port 28015", a); Assert.Contains("+server.maxplayers 12", a);
        Assert.Contains("+rcon.ip 127.0.0.1", a); Assert.Contains("+server.level \"Procedural Map\"", a); Assert.Contains("+server.worldsize 3500", a); Assert.Contains("+server.seed 777", a);
        Assert.DoesNotContain("levelurl", a);
    }

    [Fact]
    public void CustomMap_UsesLevelUrl_NotWorldSizeOrSeed()
    {
        var map = new MapEntry("abcd", "m", "m.map", 1, new string('a', 64), DateTimeOffset.UtcNow);
        var a = ServerLaunchBuilder.BuildArguments(new OwnServerSettings { RconPassword = "pw" }, "x.log", map);
        Assert.Contains("+server.levelurl \"http://127.0.0.1:28080/maps/aaaaaaaaaaaaaaaa.map\"", a);
        Assert.DoesNotContain("worldsize", a); Assert.DoesNotContain("+server.seed", a); Assert.DoesNotContain("Procedural", a);
    }

    [Fact]
    public void PortCheck_DetectsBusyPort()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); var busy = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        try { Assert.False(ServerLaunchBuilder.IsPortFree(busy)); } finally { l.Stop(); }
    }
}

public class OwnServerSteamCmdTests : IClassFixture<OwnServerFixture>
{
    private readonly OwnServerFixture _f; public OwnServerSteamCmdTests(OwnServerFixture f) { _f = f; }

    [Fact]
    public void Arguments_UseAnonymousLogin_AppId258550_AndValidateOnRequest()
    {
        var a = SteamCmdService.BuildArguments(@"C:\x y\DedicatedServer", true);
        Assert.Equal("+force_install_dir \"C:\\x y\\DedicatedServer\" +login anonymous +app_update 258550 validate +quit", a);
        Assert.DoesNotContain("validate", SteamCmdService.BuildArguments("C:\\d", false));
        Assert.True(a.IndexOf("+force_install_dir", StringComparison.Ordinal) < a.IndexOf("+login", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Update state (0x61) downloading, progress: 45.23 (4123456789 / 9123456789)", "Загрузка", 45.23)]
    [InlineData("Update state (0x5) verifying install, progress: 12.10 (1 / 2)", "Проверка файлов", 12.1)]
    [InlineData("Update state (0x11) preallocating, progress: 3.00 (1 / 2)", "Подготовка места", 3.0)]
    [InlineData("Success! App '258550' fully installed.", "Готово", 100.0)]
    [InlineData("Success! App '258550' already up to date.", "Готово", 100.0)]
    public void ProgressLines_AreParsed(string line, string phase, double pct)
    {
        var p = SteamCmdService.ParseLine(line)!; Assert.Equal(phase, p.Phase); Assert.Equal(pct, p.Percent!.Value, 2);
    }

    [Fact]
    public void ErrorLines_AreRecognized_AndExplained()
    {
        var p = SteamCmdService.ParseLine("Error! App '258550' state is 0x202 after update job.")!;
        Assert.Equal("Ошибка", p.Phase); Assert.Contains("места", SteamCmdService.ExplainError(p.Line));
        Assert.Null(SteamCmdService.ParseLine("   "));
        Assert.Equal("", SteamCmdService.ParseLine("Redirecting stderr to log")!.Phase);
    }

    [Fact]
    public void FreeSpaceCheck_WorksForExistingAndNotYetCreatedFolders()
    {
        Assert.Null(SteamCmdService.CheckFreeSpace(Path.Combine(_f.Temp, "not", "created", "yet"), 1024));
        Assert.Contains("Недостаточно места", SteamCmdService.CheckFreeSpace(_f.Temp, long.MaxValue)!);
    }

    [Fact]
    public void InstalledState_AndBuildId_AreDetectedFromManifest()
    {
        Assert.False(_f.Paths.IsInstalled);
        _f.FakeInstall();
        Assert.True(_f.Paths.IsInstalled);
        Assert.Equal("123456", SteamCmdService.ReadBuildId(_f.Paths.Manifest));
    }
}

public class OwnServerLogTests : IClassFixture<OwnServerFixture>
{
    private readonly OwnServerFixture _f; public OwnServerLogTests(OwnServerFixture f) { _f = f; }

    [Theory]
    [InlineData("1.2.3.4:5555/76561198012345678/Alex joined [windows/76561198012345678]", LogKind.Join)]
    [InlineData("1.2.3.4:5555/76561198012345678/Alex disconnecting: disconnect", LogKind.Leave)]
    [InlineData("NullReferenceException: Object reference not set", LogKind.Error)]
    [InlineData("Server startup complete", LogKind.Startup)]
    [InlineData("[CHAT] Alex: hi", LogKind.Chat)]
    [InlineData("[RustCompanion] Запускаю сервер", LogKind.Companion)]
    [InlineData("Loading map from levelurl http://127.0.0.1:28080/maps/x.map", LogKind.Map)]
    [InlineData("just something", LogKind.Info)]
    public void Lines_AreClassified(string line, LogKind kind) => Assert.Equal(kind, LogClassifier.Classify(line));

    [Fact]
    public void Tail_ReadsOnlyNewLines_AndHandlesPartialLinesAndRecreation()
    {
        var f = Path.Combine(_f.Temp, "tail.log"); File.WriteAllText(f, "one\r\ntwo\r\npar");
        var t = new LogTail(f);
        Assert.Equal(new[] { "one", "two" }, t.ReadNew());
        File.AppendAllText(f, "tial\r\nthree\r\n");
        Assert.Equal(new[] { "partial", "three" }, t.ReadNew());
        Assert.Empty(t.ReadNew());
        File.WriteAllText(f, "fresh\r\n");                         // файл пересоздан
        Assert.Equal(new[] { "fresh" }, t.ReadNew());
    }

    [Fact]
    public void Archive_KeepsPreviousSessions_AndPrunesOldOnes()
    {
        for (var i = 0; i < 25; i++) File.WriteAllText(Path.Combine(_f.Paths.Logs, $"rust-20260101-0000{i:00}.log"), "x" + i);
        Assert.Equal(25, LogArchive.ListSessions(_f.Paths).Count);
        LogArchive.Prune(_f.Paths);
        var left = LogArchive.ListSessions(_f.Paths); Assert.Equal(LogArchive.KeepSessions, left.Count);
        Assert.Contains("rust-20260101-000024.log", left[0]);                       // новые — первыми
        LogArchive.AppendCompanion(_f.Paths, "тест");
        Assert.Contains("[RustCompanion] тест", File.ReadAllText(_f.Paths.CompanionLog));
        Assert.Single(LogArchive.ReadLast(left[0], 10));
    }
}

public class OwnServerCleanTests : IClassFixture<OwnServerFixture>
{
    private readonly OwnServerFixture _f; public OwnServerCleanTests(OwnServerFixture f) { _f = f; }

    [Fact]
    public async Task Clean_RemovesServer_KeepsMapsConfigAdminsBackups_AndAllowsReinstall()
    {
        _f.FakeInstall();
        var lib = new MapLibrary(_f.Paths); await lib.ImportAsync(_f.MakeMapFile("keep.map", 6000, 4));
        new AdminRosterStore(_f.Paths).Save(new[] { new AdminEntry("76561198012345678", AdminRole.Owner, "Boss") });
        new OwnServerConfigStore(_f.Paths).Save(new OwnServerSettings { Name = "Keep me", RconPassword = "pw" });
        File.WriteAllText(Path.Combine(_f.Paths.Backups, "world-backup.zip"), "backup");
        File.SetAttributes(_f.Paths.RustExe, FileAttributes.ReadOnly);                    // даже «только чтение» не мешает удалению

        var cleaner = new OwnServerCleaner(_f.Paths);
        Assert.True(await cleaner.MeasureAsync() > 0);
        var r = await cleaner.CleanAsync();
        Assert.True(r.Ok, r.Message);
        Assert.False(Directory.Exists(_f.Paths.DedicatedServer)); Assert.False(Directory.Exists(_f.Paths.SteamCmd)); Assert.False(_f.Paths.IsInstalled);
        Assert.Single(new MapLibrary(_f.Paths).List()); Assert.True(File.Exists(Path.Combine(_f.Paths.Maps, new MapLibrary(_f.Paths).List()[0].FileName)));
        Assert.Single(new AdminRosterStore(_f.Paths).Load()); Assert.Equal("Keep me", new OwnServerConfigStore(_f.Paths).Load().Name);
        Assert.True(File.Exists(Path.Combine(_f.Paths.Backups, "world-backup.zip")));
        Assert.Equal(0, await cleaner.MeasureAsync());
        _f.FakeInstall(); Assert.True(_f.Paths.IsInstalled);                                // после очистки можно установить заново
    }
}

public class OwnServerRconTests
{
    [Fact]
    public void ServerInfo_IsParsed()
    {
        var i = Rcon.ParseServerInfo("{\"Hostname\":\"My\",\"MaxPlayers\":50,\"Players\":3,\"Queued\":1,\"Map\":\"Procedural Map\",\"Uptime\":120}")!;
        Assert.Equal(("My", 3, 50, 1, "Procedural Map", 120), (i.Hostname, i.Players, i.MaxPlayers, i.Queued, i.Map, i.Uptime));
        Assert.Null(Rcon.ParseServerInfo("not json"));
    }

    [Fact]
    public async Task Execute_ReturnsNull_WhenNothingListens() => Assert.Null(await Rcon.ExecuteAsync(1, "x", "serverinfo", TimeSpan.FromSeconds(2), default));
}

public class OwnServerSteamCmdDownloadTests : IClassFixture<OwnServerFixture>
{
    private readonly OwnServerFixture _f; public OwnServerSteamCmdDownloadTests(OwnServerFixture f) { _f = f; }

    internal static byte[] FakeExe(byte fill = 7) { var b = Enumerable.Repeat(fill, 60_000).ToArray(); b[0] = (byte)'M'; b[1] = (byte)'Z'; return b; }

    private static byte[] ZipBytes(params (string Name, string Text)[] entries)
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
            foreach (var (n, t) in entries) { var e = z.CreateEntry(n); using var w = new StreamWriter(e.Open()); w.Write(t); }
        return ms.ToArray();
    }

    private sealed class Stub : HttpMessageHandler
    {
        public readonly List<string> Urls = new(); public Func<string, HttpResponseMessage> Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Urls.Add(r.RequestUri!.ToString()); return Task.FromResult(Respond(r.RequestUri.ToString())); }
    }

    private static string FakeExeText() => "MZ" + new string('x', 60_000);       // текстовое представление для ZipBytes (содержимое важно только заголовком и размером)

    private static OwnServerPaths Fresh(string temp, string name) { var p = new OwnServerPaths(Path.Combine(temp, name, "RustCompanion")); p.EnsureFolders(); return p; }

    [Fact]
    public async Task FirstUrlFailsWithSsl_NextOfficialMirrorIsUsed()
    {
        var paths = Fresh(_f.Temp, "dl1"); var stub = new Stub();
        stub.Respond = url => url.Contains("steamcdn-a") ? throw new HttpRequestException("The SSL connection could not be established", new System.Security.Authentication.AuthenticationException("bad cert"))
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(ZipBytes(("steamcmd.exe", FakeExeText()))) };
        var svc = new SteamCmdService(paths, new HttpClient(stub), TimeSpan.Zero);
        await svc.EnsureSteamCmdAsync(null, default);
        Assert.True(File.Exists(paths.SteamCmdExe));
        Assert.Equal(2, stub.Urls.Count); Assert.Contains("steamcdn-a.akamaihd.net", stub.Urls[0]); Assert.Contains("cdn.cloudflare.steamstatic.com", stub.Urls[1]);
        Assert.All(stub.Urls, u => Assert.StartsWith("https://", u));
        await svc.EnsureSteamCmdAsync(null, default);                      // повторно не качает
        Assert.Equal(2, stub.Urls.Count);
    }

    [Fact]
    public async Task AllMirrorsFail_ErrorListsEveryReason_AndSuggestsManualInstall()
    {
        var paths = Fresh(_f.Temp, "dl2"); var stub = new Stub { Respond = _ => throw new HttpRequestException("The SSL connection could not be established", new System.Security.Authentication.AuthenticationException("handshake failed")) };
        var ex = await Assert.ThrowsAsync<IOException>(() => new SteamCmdService(paths, new HttpClient(stub), TimeSpan.Zero).EnsureSteamCmdAsync(null, default));
        Assert.Equal(3, stub.Urls.Count);
        Assert.Contains("steamcdn-a.akamaihd.net", ex.Message); Assert.Contains("handshake failed", ex.Message); Assert.Contains("Указать SteamCMD вручную", ex.Message);
        Assert.False(File.Exists(paths.SteamCmdExe));
    }

    [Fact]
    public void Describe_ShowsInnerExceptions()
    {
        var m = SteamCmdService.Describe(new HttpRequestException("outer", new System.Security.Authentication.AuthenticationException("inner cert")));
        Assert.Contains("outer", m); Assert.Contains("inner cert", m);
    }

    [Fact]
    public void ManualImport_AcceptsZipAndExe_RejectsOthersAndUnsafeZips()
    {
        var paths = Fresh(_f.Temp, "dl3"); var svc = new SteamCmdService(paths);
        var zip = Path.Combine(_f.Temp, "steamcmd.zip"); File.WriteAllBytes(zip, ZipBytes(("steamcmd.exe", FakeExeText())));
        svc.ImportSteamCmd(zip); Assert.True(File.Exists(paths.SteamCmdExe));
        File.Delete(paths.SteamCmdExe);
        var exe = Path.Combine(_f.Temp, "steamcmd.exe"); File.WriteAllBytes(exe, FakeExe());
        svc.ImportSteamCmd(exe); Assert.True(File.Exists(paths.SteamCmdExe));
        var txt = Path.Combine(_f.Temp, "readme.txt"); File.WriteAllText(txt, "x"); Assert.Throws<InvalidDataException>(() => svc.ImportSteamCmd(txt));
        var evil = Path.Combine(_f.Temp, "evil.zip"); File.WriteAllBytes(evil, ZipBytes(("steamcmd.exe", "x"), ("../escape.txt", "bad")));
        Assert.Throws<InvalidDataException>(() => svc.ImportSteamCmd(evil)); Assert.False(File.Exists(Path.Combine(_f.Temp, "dl3", "escape.txt")));
        Assert.Throws<FileNotFoundException>(() => svc.ImportSteamCmd(Path.Combine(_f.Temp, "missing.zip")));
    }
}
