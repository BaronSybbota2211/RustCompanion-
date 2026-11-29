using RustCompanion.Core.Models;
using RustCompanion.Core.RustPlus;
using Xunit;

namespace RustCompanion.Tests;

public class TeamDeathTests
{
    private sealed class Rig
    {
        public readonly FakeClock Clock = new();
        public readonly List<string> Sent = new();
        public readonly AppSettings Settings = new();
        public RustPlusTeamDeathService Svc;
        public Rig() => Svc = new RustPlusTeamDeathService((t, _) => { Sent.Add(t); return Task.FromResult(RpResult.Success); }, () => Settings, Clock, () => 4000, (_, _) => Task.CompletedTask, () => TimeSpan.Zero);
    }

    private static RpTeam Team(params RpMember[] m) => new(null, m);
    private static RpMember M(ulong id, string name, bool? alive, double? x = 500, double? y = 3500) => new(id, name, true, alive, x, y);

    [Fact]
    public async Task Death_IsAnnounced_WithNameCellAndLocalTime()
    {
        var r = new Rig();
        await r.Svc.HandleAsync(1, Team(M(1, "Alex", true)));
        var sent = await r.Svc.HandleAsync(1, Team(M(1, "Alex", false)));
        var expected = RustPlusTeamDeathService.Format("Alex", RpGrid.Cell(500, 3500, 4000), r.Clock.UtcNow);
        Assert.Equal(new[] { expected }, sent);
        Assert.Contains("Alex", expected); Assert.Contains("квадрат " + RpGrid.Cell(500, 3500, 4000), expected);
        Assert.Equal(expected, Assert.Single(r.Sent));
    }

    [Fact]
    public async Task AlreadyDead_OnFirstObservation_IsNotAnnounced_AndSecondUpdateDoesNotRepeat()
    {
        var r = new Rig();
        Assert.Empty(await r.Svc.HandleAsync(1, Team(M(1, "Alex", false))));
        Assert.Empty(await r.Svc.HandleAsync(1, Team(M(1, "Alex", false))));
        Assert.Empty(r.Sent);
    }

    [Fact]
    public async Task SecondDeath_AfterRespawn_IsAnnouncedAgain_ButStillDeadIsNot()
    {
        var r = new Rig();
        await r.Svc.HandleAsync(1, Team(M(1, "Alex", true)));
        Assert.Single(await r.Svc.HandleAsync(1, Team(M(1, "Alex", false))));
        Assert.Empty(await r.Svc.HandleAsync(1, Team(M(1, "Alex", false))));
        await r.Svc.HandleAsync(1, Team(M(1, "Alex", true)));
        r.Clock.Advance(TimeSpan.FromMinutes(1));      // вторая смерть позже первой (иначе одинаковый текст считается повтором чужого приложения)
        Assert.Single(await r.Svc.HandleAsync(1, Team(M(1, "Alex", false))));
        Assert.Equal(2, r.Sent.Count);
    }

    [Fact]
    public async Task UnknownAliveState_DoesNotCountAsDeath()
    {
        var r = new Rig();
        await r.Svc.HandleAsync(1, Team(M(1, "Alex", true)));
        Assert.Empty(await r.Svc.HandleAsync(1, Team(M(1, "Alex", null))));
    }

    [Fact]
    public async Task SettingOff_SendsNothing_ButStateIsTracked()
    {
        var r = new Rig(); r.Settings.TeamDeathAnnounce = false;
        await r.Svc.HandleAsync(1, Team(M(1, "Alex", true)));
        Assert.Empty(await r.Svc.HandleAsync(1, Team(M(1, "Alex", false))));
        r.Settings.TeamDeathAnnounce = true;
        Assert.Empty(await r.Svc.HandleAsync(1, Team(M(1, "Alex", false))));   // смерть уже учтена, позже не «всплывёт»
    }

    [Fact]
    public async Task SameMessageFromTeammateApp_IsNotDuplicated()
    {
        var r = new Rig();
        await r.Svc.HandleAsync(1, Team(M(1, "Alex", true)));
        r.Svc.RememberChat(RustPlusTeamDeathService.Format("Alex", RpGrid.Cell(500, 3500, 4000), r.Clock.UtcNow));
        Assert.Empty(await r.Svc.HandleAsync(1, Team(M(1, "Alex", false))));
        Assert.Empty(r.Sent);
    }

    [Fact]
    public async Task OtherServer_OrLongGap_StartsObservationOver()
    {
        var r = new Rig();
        await r.Svc.HandleAsync(1, Team(M(1, "Alex", true)));
        Assert.Empty(await r.Svc.HandleAsync(2, Team(M(1, "Alex", false))));           // другой сервер — заново, без объявления
        await r.Svc.HandleAsync(2, Team(M(1, "Alex", true)));
        r.Clock.UtcNow = r.Clock.UtcNow.AddMinutes(10);                                  // долгий разрыв связи
        Assert.Empty(await r.Svc.HandleAsync(2, Team(M(1, "Alex", false))));
    }

    [Fact]
    public async Task DeathPosition_FallsBackToLastAlivePosition_WhenRustPlusSendsNone()
    {
        var r = new Rig();
        await r.Svc.HandleAsync(1, Team(M(1, "Alex", true, 1200, 800)));
        var sent = await r.Svc.HandleAsync(1, Team(M(1, "Alex", false, 0, 0)));
        Assert.Contains("квадрат " + RpGrid.Cell(1200, 800, 4000), Assert.Single(sent));
    }

    [Fact]
    public void Format_WithoutCell_AndSanitizesName()
    {
        var t = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.StartsWith("Смерть: Bob — ", RustPlusTeamDeathService.Format("Bob", null, t));
        Assert.DoesNotContain("\n", RustPlusTeamDeathService.Format("Bo\nb", "K12", t));
        Assert.True(RustPlusTeamDeathService.Format(new string('x', 100), "K12", t).Length < 90);
    }
}
