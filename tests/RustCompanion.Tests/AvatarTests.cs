using RustCompanion.Core.Models;
using RustCompanion.Core.Net;
using Xunit;

namespace RustCompanion.Tests;

public class AvatarTests
{
    private const string Full = "https://avatars.steamstatic.com/abc_full.jpg";

    private sealed class FakeSteam : ISteamStatusSource
    {
        public int Calls; public SourceResult<IReadOnlyList<SteamPlayerStatus>> Result = SourceResult<IReadOnlyList<SteamPlayerStatus>>.Fail(SourceState.NotConfigured, "нет ключа");
        public Task<SourceResult<SteamPlayerStatus>> GetStatusAsync(string steamId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SourceResult<SteamPlayerStatus>> ResolveAsync(string input, CancellationToken ct) => throw new NotSupportedException();
        public Task<SourceResult<IReadOnlyList<SteamPlayerStatus>>> GetStatusesAsync(IReadOnlyList<string> steamIds, CancellationToken ct) { Calls++; return Task.FromResult(Result); }
    }

    [Fact] public void Parse_ReadsAvatarFull()
    {
        var json = "{\"response\":{\"players\":[{\"steamid\":\"76561198000000001\",\"personaname\":\"A\",\"personastate\":1,\"communityvisibilitystate\":3,\"avatarfull\":\"" + Full + "\"}]}}";
        Assert.Equal(Full, SteamClient.Parse("76561198000000001", json).Value!.AvatarUrl);
        Assert.Equal(Full, SteamClient.ParseMany(json)[0].AvatarUrl);
    }

    [Fact] public void Parse_FallsBackToSmallerAvatar_AndIgnoresNonHttps()
    {
        var json = "{\"response\":{\"players\":[{\"steamid\":\"76561198000000001\",\"avatarfull\":\"http://x/y.jpg\",\"avatarmedium\":\"" + Full + "\"}]}}";
        Assert.Equal(Full, SteamClient.ParseMany(json)[0].AvatarUrl);
        Assert.Null(SteamClient.ParseMany("{\"response\":{\"players\":[{\"steamid\":\"76561198000000002\"}]}}")[0].AvatarUrl);
    }

    [Theory]
    [InlineData("<profile><avatarFull><![CDATA[https://avatars.steamstatic.com/abc_full.jpg]]></avatarFull></profile>")]
    [InlineData("<profile><avatarFull>https://avatars.steamstatic.com/abc_full.jpg</avatarFull></profile>")]
    public void ProfileXml_ReadsAvatar(string xml) => Assert.Equal(Full, SteamAvatars.ParseProfileXml(xml));

    [Fact] public void ProfileXml_NoAvatar_IsNull()
    {
        Assert.Null(SteamAvatars.ParseProfileXml("<profile><error><![CDATA[The specified profile could not be found.]]></error></profile>"));
        Assert.Null(SteamAvatars.ParseProfileXml(null));
    }

    [Fact] public async Task Service_UsesApi_ThenCaches()
    {
        var steam = new FakeSteam { Result = SourceResult<IReadOnlyList<SteamPlayerStatus>>.Ok(new[]
            { new SteamPlayerStatus("76561198000000001", "A", 1, true, null, null, DateTimeOffset.UtcNow, Full) }) };
        var clock = new FakeClock();
        var svc = new SteamAvatarService(steam, null, clock);
        Assert.True(svc.NeedsLookup(new ulong[] { 76561198000000001 }));
        Assert.True(await svc.EnsureAsync(new ulong[] { 76561198000000001 }));
        Assert.Equal(Full, svc.TryGet(76561198000000001));
        Assert.False(svc.NeedsLookup(new ulong[] { 76561198000000001 }));
        Assert.False(await svc.EnsureAsync(new ulong[] { 76561198000000001 }));
        Assert.Equal(1, steam.Calls);
    }

    [Fact] public async Task Service_Failure_IsCachedBriefly_NoRetryLoop()
    {
        var steam = new FakeSteam(); var clock = new FakeClock();
        var svc = new SteamAvatarService(steam, null, clock);
        var ids = new ulong[] { 76561198000000009 };
        Assert.False(await svc.EnsureAsync(ids));
        Assert.Null(svc.TryGet(ids[0]));
        Assert.False(svc.NeedsLookup(ids));                       // сразу повторно не спрашиваем
        clock.Advance(SteamAvatarService.FailureTtl + TimeSpan.FromSeconds(1));
        Assert.True(svc.NeedsLookup(ids));                        // через несколько минут — можно повторить
    }

    [Fact] public void Remember_IgnoresNonHttps()
    {
        var svc = new SteamAvatarService(new FakeSteam(), null, new FakeClock());
        svc.Remember(1, "http://x/y.jpg"); Assert.Null(svc.TryGet(1));
        svc.Remember(1, Full); Assert.Equal(Full, svc.TryGet(1));
    }
}
