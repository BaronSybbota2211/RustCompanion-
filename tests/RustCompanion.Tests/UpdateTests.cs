using System.IO.Compression;
using System.Net;
using System.Text;
using RustCompanion.Updates;
using Xunit;

namespace RustCompanion.Tests;

public class UpdateReleaseParsingTests
{
    private const string Pfx = "https://github.com/BaronSybbota2211/RustCompanion-/releases/download/v1.27.0/";
    private static string Json(string assets, string extra = "") =>
        "{\"tag_name\":\"v1.27.0\",\"draft\":false,\"prerelease\":false,\"body\":\"Новая карта\\nдетали\"," + extra + "\"assets\":[" + assets + "]}";
    private static string Asset(string name, string urlPrefix = Pfx, string? digest = null, long size = 1000) =>
        "{\"name\":\"" + name + "\",\"size\":" + size + ",\"browser_download_url\":\"" + urlPrefix + name + "\"" + (digest is null ? "" : ",\"digest\":\"" + digest + "\"") + "}";

    [Theory]
    [InlineData("v1.27.0", "1.27.0.0")]
    [InlineData("1.27", "1.27.0.0")]
    [InlineData("V2.0.1-beta", "2.0.1.0")]
    public void Versions_AreParsedAndNormalized(string tag, string expected)
    {
        Assert.True(GitHubReleases.TryParseVersion(tag, out var v));
        Assert.Equal(expected, v.ToString());
    }

    [Fact] public void Garbage_TagIsRejected() => Assert.False(GitHubReleases.TryParseVersion("latest", out _));

    [Fact]
    public void Package_IsTaken_FromReleaseAssets_WithDigestAndNotes()
    {
        var hex = new string('a', 64);
        var (info, err) = GitHubReleases.Parse(Json(Asset("RustCompanion-1.27.0-win-x64.zip", digest: "sha256:" + hex) + "," + Asset("notes.txt")));
        Assert.Null(err); Assert.NotNull(info);
        Assert.Equal(new Version(1, 27, 0, 0), info!.Version);
        Assert.Equal("RustCompanion-1.27.0-win-x64.zip", info.Package.Name);
        Assert.Equal(hex, info.Package.Sha256);
        Assert.StartsWith("Новая карта", info.Notes);
    }

    [Fact]
    public void ChecksumFile_IsFound_WhenNoDigest()
    {
        var (info, _) = GitHubReleases.Parse(Json(Asset("RustCompanion-1.27.0-win-x64.zip") + "," + Asset("RustCompanion-1.27.0-win-x64.zip.sha256")));
        Assert.NotNull(info!.ChecksumFile); Assert.Null(info.Package.Sha256);
    }

    [Fact]
    public void Assets_FromOtherRepositories_OrHosts_AreIgnored()
    {
        var evil = Asset("RustCompanion-9.9.9-win-x64.zip", "https://evil.example.com/releases/download/v1/");
        var other = Asset("RustCompanion-9.9.9-win-x64.zip", "https://github.com/someone/else/releases/download/v1/");
        var (info, err) = GitHubReleases.Parse(Json(evil + "," + other));
        Assert.Null(info); Assert.NotNull(err);
    }

    [Fact]
    public void Draft_AndPrerelease_AreNotUsed()
    {
        Assert.Null(GitHubReleases.Parse(Json(Asset("RustCompanion-1.zip")).Replace("\"prerelease\":false", "\"prerelease\":true")).Info);
        Assert.Null(GitHubReleases.Parse(Json(Asset("RustCompanion-1.zip")).Replace("\"draft\":false", "\"draft\":true")).Info);
    }

    [Fact]
    public void Release_WithoutZip_OrWithBadJson_IsRejected()
    {
        Assert.Null(GitHubReleases.Parse(Json(Asset("readme.txt"))).Info);
        Assert.Null(GitHubReleases.Parse("not json").Info);
    }

    [Fact]
    public void Checksum_TextFormats_AreUnderstood()
    {
        var h = new string('b', 64);
        Assert.Equal(h, GitHubReleases.FindChecksum(h + "\n", "x.zip"));
        Assert.Equal(h, GitHubReleases.FindChecksum(h + "  RustCompanion.zip\n" + new string('c', 64) + "  other.zip", "RustCompanion.zip"));
        Assert.Equal(h, GitHubReleases.FindChecksum(h + " *RustCompanion.zip", "RustCompanion.zip"));
        Assert.Null(GitHubReleases.FindChecksum(h + "  other.zip\n" + new string('c', 64) + "  another.zip", "RustCompanion.zip"));
    }
}

public class UpdateClientTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Calls++; return Task.FromResult(Respond(r)); }
    }
    private static (UpdateClient Client, Stub Stub) Make() { var s = new Stub(); return (new UpdateClient(new HttpClient(s)), s); }

    [Fact]
    public async Task NotFound_IsNoReleases_RateLimit_IsReported_ServerError_IsBadResponse()
    {
        var (c, s) = Make();
        s.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound); Assert.Equal(LatestKind.NoReleases, (await c.GetLatestAsync(default)).Kind);
        s.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden); Assert.Equal(LatestKind.RateLimited, (await c.GetLatestAsync(default)).Kind);
        s.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError); Assert.Equal(LatestKind.BadResponse, (await c.GetLatestAsync(default)).Kind);
    }

    [Fact]
    public async Task NetworkFailure_IsReportedAsNetworkError()
    {
        var (c, s) = Make();
        s.Respond = _ => throw new HttpRequestException("no network");
        var r = await c.GetLatestAsync(default);
        Assert.Equal(LatestKind.NetworkError, r.Kind); Assert.Contains("no network", r.Message);
    }

    [Fact]
    public async Task OkResponse_IsParsed_ToReleaseInfo()
    {
        var (c, s) = Make();
        s.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"tag_name\":\"v1.30.0\",\"assets\":[{\"name\":\"RustCompanion-1.30.0-win-x64.zip\",\"size\":5,\"browser_download_url\":\"https://github.com/BaronSybbota2211/RustCompanion-/releases/download/v1.30.0/RustCompanion-1.30.0-win-x64.zip\"}]}", Encoding.UTF8, "application/json") };
        var r = await c.GetLatestAsync(default);
        Assert.Equal(LatestKind.Ok, r.Kind); Assert.Equal(new Version(1, 30, 0, 0), r.Info!.Version);
    }

    [Fact]
    public async Task Download_FromForeignUrl_IsRefused_WithoutAnyRequest()
    {
        var (c, s) = Make();
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.DownloadAsync(new ReleaseAsset("RustCompanion.zip", "https://raw.githubusercontent.com/BaronSybbota2211/RustCompanion-/main/RustCompanion.exe", 0, null), Path.Combine(dir, "a.zip"), null, default));
            Assert.Equal(0, s.Calls);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class UpdateInstallTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rc-upd-").FullName;
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private string Dir(string name) { var p = Path.Combine(_root, name); Directory.CreateDirectory(p); return p; }
    private static void Write(string dir, string rel, string text) { var p = Path.Combine(dir, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
    private string Zip(params (string Name, string Text)[] entries)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (n, t) in entries) { var e = z.CreateEntry(n); using var w = new StreamWriter(e.Open()); w.Write(t); }
        return path;
    }

    [Fact]
    public void Extract_PlacesFiles_AndStripsSingleRootFolder()
    {
        var files = SafeZip.Extract(Zip(("RustCompanion/RustCompanion.exe", "new"), ("RustCompanion/app.ico", "ico")), Dir("out"));
        Assert.Contains("RustCompanion.exe", files);
        Assert.Equal("new", File.ReadAllText(Path.Combine(_root, "out", "RustCompanion.exe")));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("sub/../../evil.txt")]
    [InlineData("C:/Windows/evil.txt")]
    [InlineData("/etc/evil.txt")]
    public void Extract_RejectsPathsOutsideTheFolder(string name)
    {
        Assert.Throws<InvalidDataException>(() => SafeZip.Extract(Zip(("RustCompanion.exe", "x"), (name, "bad")), Dir("out2")));
        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
    }

    [Fact]
    public async Task Hash_IsComputed_AndComparedCaseInsensitively()
    {
        var f = Path.Combine(_root, "h.txt"); File.WriteAllText(f, "abc");
        var h = await FileHash.Sha256Async(f);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", h);
        Assert.True(FileHash.Equal(h.ToUpperInvariant(), h));
        Assert.False(FileHash.Equal(h, new string('0', 64)));
    }

    [Fact]
    public void Apply_ReplacesFiles_AddsNewOnes_AndRemovesBackups()
    {
        var install = Dir("install"); var staging = Dir("stage");
        Write(install, "RustCompanion.exe", "old"); Write(install, "keep.txt", "keep");
        Write(staging, "RustCompanion.exe", "new"); Write(staging, "sub/extra.dll", "x");
        var r = InstallApplier.Apply(staging, install, new[] { "RustCompanion.exe", Path.Combine("sub", "extra.dll") });
        Assert.True(r.Ok); Assert.Equal(2, r.Replaced);
        Assert.Equal("new", File.ReadAllText(Path.Combine(install, "RustCompanion.exe")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(install, "keep.txt")));
        Assert.Empty(Directory.GetFiles(install, "*" + InstallApplier.BackupSuffix, SearchOption.AllDirectories));
    }

    [Fact]
    public void Apply_RollsBack_EverythingWhenALaterStepFails()
    {
        var install = Dir("install2"); var staging = Dir("stage2");
        Write(install, "RustCompanion.exe", "old-exe"); Write(install, "app.ico", "old-ico");
        Write(staging, "RustCompanion.exe", "new-exe"); Write(staging, "app.ico", "new-ico");
        // третий файл заявлен, но не подготовлен: установка падает после замены двух первых
        var r = InstallApplier.Apply(staging, install, new[] { "RustCompanion.exe", "app.ico", "missing.dll" });
        Assert.False(r.Ok); Assert.NotNull(r.Error);
        Assert.Equal("old-exe", File.ReadAllText(Path.Combine(install, "RustCompanion.exe")));
        Assert.Equal("old-ico", File.ReadAllText(Path.Combine(install, "app.ico")));
        Assert.False(File.Exists(Path.Combine(install, "missing.dll")));
        Assert.Empty(Directory.GetFiles(install, "*" + InstallApplier.BackupSuffix, SearchOption.AllDirectories));
    }

    [Fact]
    public void Apply_RollsBack_WhenATargetFileIsLocked()
    {
        if (!OperatingSystem.IsWindows()) return;     // блокировка открытого файла — особенность Windows
        var install = Dir("install3"); var staging = Dir("stage3");
        Write(install, "a.txt", "old-a"); Write(install, "b.txt", "old-b");
        Write(staging, "a.txt", "new-a"); Write(staging, "b.txt", "new-b");
        using (new FileStream(Path.Combine(install, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None))   // b.txt занят, как запущенная программа
        {
            var r = InstallApplier.Apply(staging, install, new[] { "a.txt", "b.txt" });
            Assert.False(r.Ok);
        }
        Assert.Equal("old-a", File.ReadAllText(Path.Combine(install, "a.txt")));
        Assert.Equal("old-b", File.ReadAllText(Path.Combine(install, "b.txt")));
    }

    [Fact]
    public void Cleanup_RemovesLeftoverBackupsAndStaging()
    {
        var install = Dir("install4");
        Write(install, "RustCompanion.exe" + InstallApplier.BackupSuffix, "old"); Write(install, Path.Combine(InstallApplier.StagingFolder, "x", "f.bin"), "z"); Write(install, "RustCompanion.exe", "live");
        InstallApplier.CleanupLeftovers(install);
        Assert.False(File.Exists(Path.Combine(install, "RustCompanion.exe" + InstallApplier.BackupSuffix)));
        Assert.False(Directory.Exists(Path.Combine(install, InstallApplier.StagingFolder)));
        Assert.True(File.Exists(Path.Combine(install, "RustCompanion.exe")));
    }
}

public class UpdateSignalTests
{
    [Fact]
    public async Task Request_ReachesAListeningApp_AndFalseWhenNobodyListens()
    {
        if (!OperatingSystem.IsWindows()) return;                       // именованные события доступны только в Windows
        Assert.False(UpdateSignal.Request());
        var tcs = new TaskCompletionSource<bool>();
        using (UpdateSignal.Listen(() => tcs.TrySetResult(true)))
        {
            Assert.True(UpdateSignal.Request());
            Assert.True(await Task.WhenAny(tcs.Task, Task.Delay(5000)) == tcs.Task);
        }
        Assert.False(UpdateSignal.Request());
    }
}
