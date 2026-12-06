using System.Net;
using RustCompanion.Updates;
using Xunit;

namespace RustCompanion.Tests;

/// <summary>Смена бренда на Wipe Nexus: обновления ищутся в новом репозитории и по-прежнему принимаются файлы со старым адресом (RustCompanion-). Сеть не нужна.</summary>
public class RebrandUpdateTests
{
    private const string NewPfx = "https://github.com/BaronSybbota2211/Wipe-Nexus/releases/download/v1.30.0/";
    private const string OldPfx = "https://github.com/BaronSybbota2211/RustCompanion-/releases/download/v1.30.0/";

    private static string Json(string prefix) =>
        "{\"tag_name\":\"v1.30.0\",\"draft\":false,\"prerelease\":false,\"assets\":[{\"name\":\"RustCompanion-1.30.0-win-x64.zip\",\"size\":5,\"browser_download_url\":\"" + prefix + "RustCompanion-1.30.0-win-x64.zip\"}]}";

    private sealed class Stub : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<string> Urls { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Urls.Add(r.RequestUri!.AbsoluteUri); return Task.FromResult(Respond(r)); }
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    [Fact] public void DefaultRepository_IsWipeNexus()
    {
        Assert.Equal("BaronSybbota2211", GitHubReleases.Owner);
        Assert.Equal("Wipe-Nexus", GitHubReleases.Repo);
        Assert.Equal("https://api.github.com/repos/BaronSybbota2211/Wipe-Nexus/releases/latest", GitHubReleases.LatestApiUrl());
    }

    [Theory]
    [InlineData(NewPfx)]
    [InlineData(OldPfx)]
    public void Parse_AcceptsReleaseFiles_FromNewAndLegacyRepositoryName(string prefix)
    {
        var (info, err) = GitHubReleases.Parse(Json(prefix));
        Assert.Null(err); Assert.NotNull(info); Assert.Equal("RustCompanion-1.30.0-win-x64.zip", info!.Package.Name);   // имя архива остаётся RustCompanion*.zip: так его ищут уже установленные версии
    }

    [Theory]
    [InlineData("https://github.com/BaronSybbota2211/Wipe-Nexus-evil/releases/download/v1/x.zip")]
    [InlineData("https://github.com/someone/Wipe-Nexus/releases/download/v1/x.zip")]
    [InlineData("https://evil.example.com/BaronSybbota2211/Wipe-Nexus/releases/download/v1/x.zip")]
    [InlineData("https://raw.githubusercontent.com/BaronSybbota2211/Wipe-Nexus/main/x.zip")]
    public void IsReleaseUrl_RejectsForeignAddresses(string url) => Assert.False(GitHubReleases.IsReleaseUrl(url));

    [Fact] public void IsReleaseUrl_LegacyNameIsOnlyAcceptedForTheDefaultRepository() =>
        Assert.False(GitHubReleases.IsReleaseUrl(OldPfx + "x.zip", "BaronSybbota2211", "SomeOtherRepo"));

    [Fact] public async Task GetLatest_UsesNewRepositoryFirst_AndDoesNotTouchTheOldOne()
    {
        var s = new Stub { Respond = _ => Ok(Json(NewPfx)) };
        var r = await new UpdateClient(new HttpClient(s)).GetLatestAsync(default);
        Assert.Equal(LatestKind.Ok, r.Kind);
        Assert.Single(s.Urls); Assert.Contains("/repos/BaronSybbota2211/Wipe-Nexus/releases/latest", s.Urls[0]);
    }

    [Fact] public async Task GetLatest_RepositoryNotRenamedYet_FallsBackToLegacyRepository()
    {
        var s = new Stub { Respond = r => r.RequestUri!.AbsoluteUri.Contains("/Wipe-Nexus/") ? new HttpResponseMessage(HttpStatusCode.NotFound) : Ok(Json(OldPfx)) };
        var r = await new UpdateClient(new HttpClient(s)).GetLatestAsync(default);
        Assert.Equal(LatestKind.Ok, r.Kind); Assert.Equal(new Version(1, 30, 0, 0), r.Info!.Version);
        Assert.Equal(2, s.Urls.Count); Assert.Contains("/RustCompanion-/releases/latest", s.Urls[1]);
    }

    [Fact] public async Task GetLatest_NothingFoundAnywhere_IsNoReleases()
    {
        var s = new Stub();
        Assert.Equal(LatestKind.NoReleases, (await new UpdateClient(new HttpClient(s)).GetLatestAsync(default)).Kind);
        Assert.Equal(2, s.Urls.Count);
    }

    [Fact] public async Task GetLatest_CustomRepository_NeverFallsBack()
    {
        var s = new Stub();
        Assert.Equal(LatestKind.NoReleases, (await new UpdateClient(new HttpClient(s), "someone", "else").GetLatestAsync(default)).Kind);
        Assert.Single(s.Urls);
    }

    [Fact] public async Task Download_FromLegacyAddress_IsNotRefused_ByTheAddressCheck()
    {
        // адрес из релиза, опубликованного до переименования, проходит проверку принадлежности (сам запрос в тесте перехватывает заглушка)
        var s = new Stub { Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var c = new UpdateClient(new HttpClient(s));
            await Assert.ThrowsAsync<HttpRequestException>(() => c.DownloadAsync(new ReleaseAsset("RustCompanion-1.30.0-win-x64.zip", OldPfx + "RustCompanion-1.30.0-win-x64.zip", 5, null), Path.Combine(dir, "a.zip"), null, default));
            Assert.Single(s.Urls);   // запрос выполнен, т.е. адрес принят
        }
        finally { Directory.Delete(dir, true); }
    }
}
