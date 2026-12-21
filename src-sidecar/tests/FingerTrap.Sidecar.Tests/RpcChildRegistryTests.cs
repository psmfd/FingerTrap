using System.Text.Json;
using FingerTrap.Sidecar.PiRpc;
using FingerTrap.Sidecar.Runtime;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed class RpcChildRegistryTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), $"rpc-children-test-{Guid.NewGuid():N}.json");

    // Fixed start times so pid+start matching is deterministic.
    private static readonly DateTime OwnerAStart = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime OwnerBStart = new(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ChildStart = new(2026, 1, 1, 10, 5, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        try { File.Delete(_path); File.Delete(_path + ".lock"); } catch (IOException) { }
    }

    private RpcChildRegistry Make(
        Func<int, DateTime?> probe, Action<int>? kill, (int, DateTime) owner) =>
        new(_path, probe, kill ?? (_ => { }), owner);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartialTreeFailure_PreservesRecordAndContinues(bool stillAlive)
    {
        var owner = Make(Alive(), null, (100, OwnerAStart));
        owner.Register(200, ChildStart, "partial");
        owner.Register(201, ChildStart, "other");
        var killed = new List<int>();
        var registry = Make(Alive((200, ChildStart), (201, ChildStart)), pid =>
        {
            if (pid == 200) throw new AggregateException(new InvalidOperationException());
            killed.Add(pid);
        }, (300, OwnerBStart));

        Assert.Equal(1, registry.ReapOrphans());
        Assert.Equal([201], killed);
        Assert.Contains("partial", File.ReadAllText(_path), StringComparison.Ordinal);
        var retry = Make(stillAlive ? Alive((200, ChildStart)) : Alive(), killed.Add, (300, OwnerBStart));
        Assert.Equal(stillAlive ? 1 : 0, retry.ReapOrphans());
        if (stillAlive) Assert.Equal([201, 200], killed); else Assert.Equal([201], killed);
        Assert.Equal("[]", File.ReadAllText(_path));
    }

    [Fact]
    public void ReapOrphans_DeadOwner_LiveMatchingChild_KillsAndDrops()
    {
        // Sidecar A (pid 100) registers child 200, then crashes.
        Make(Alive((100, OwnerAStart), (200, ChildStart)), null, (100, OwnerAStart))
            .Register(200, ChildStart, "s1");

        // Sidecar B starts: owner A (100) is dead, child 200 still alive.
        var killed = new List<int>();
        var count = Make(Alive((200, ChildStart)), killed.Add, (300, OwnerBStart)).ReapOrphans();

        Assert.Equal(1, count);
        Assert.Equal(200, Assert.Single(killed));
        // Entry dropped: a second reap finds nothing.
        Assert.Equal(0, Make(Alive((200, ChildStart)), _ => Assert.Fail("must not re-kill"), (400, OwnerBStart)).ReapOrphans());
    }

    [Fact]
    public void ReapOrphans_LiveOwner_PreservesChild_NeverKills()
    {
        Make(Alive((100, OwnerAStart), (200, ChildStart)), null, (100, OwnerAStart))
            .Register(200, ChildStart, "s1");

        // Concurrent sidecar B: owner A (100) is STILL alive — its pane is not ours to reap.
        var killed = new List<int>();
        var count = Make(Alive((100, OwnerAStart), (200, ChildStart)), killed.Add, (300, OwnerBStart)).ReapOrphans();

        Assert.Equal(0, count);
        Assert.Empty(killed);
        // Entry preserved for the live owner.
        var reReap = Make(Alive((100, OwnerAStart), (200, ChildStart)), killed.Add, (301, OwnerBStart)).ReapOrphans();
        Assert.Equal(0, reReap);
    }

    [Fact]
    public void ReapOrphans_DeadOwner_ChildPidReused_DoesNotKill()
    {
        Make(Alive((100, OwnerAStart), (200, ChildStart)), null, (100, OwnerAStart))
            .Register(200, ChildStart, "s1");

        // Owner dead; pid 200 is alive but a DIFFERENT process (start time
        // mismatch = PID reuse). Must not kill an unrelated process.
        var killed = new List<int>();
        var laterStart = ChildStart.AddHours(3);
        var count = Make(Alive((200, laterStart)), killed.Add, (300, OwnerBStart)).ReapOrphans();

        Assert.Equal(0, count);
        Assert.Empty(killed);
    }

    [Fact]
    public void ReapOrphans_DeadOwner_ChildAlreadyGone_DropsEntry_NoKill()
    {
        Make(Alive((100, OwnerAStart), (200, ChildStart)), null, (100, OwnerAStart))
            .Register(200, ChildStart, "s1");

        // Owner dead, child already exited (not alive).
        var killed = new List<int>();
        var count = Make(Alive(), killed.Add, (300, OwnerBStart)).ReapOrphans();

        Assert.Equal(0, count);
        Assert.Empty(killed);
    }

    [Fact]
    public void Unregister_RemovesOwnEntry()
    {
        var reg = Make(Alive((100, OwnerAStart), (200, ChildStart)), null, (100, OwnerAStart));
        reg.Register(200, ChildStart, "s1");
        reg.Unregister(200, ChildStart);

        // Nothing left to reap even with a dead owner.
        var killed = new List<int>();
        Assert.Equal(0, Make(Alive((200, ChildStart)), killed.Add, (300, OwnerBStart)).ReapOrphans());
        Assert.Empty(killed);
    }

    [Fact]
    public void Register_ReplacesStaleSamePidEntry()
    {
        var reg = Make(Alive((100, OwnerAStart)), null, (100, OwnerAStart));
        reg.Register(200, ChildStart, "s1");
        var newStart = ChildStart.AddMinutes(30);
        reg.Register(200, newStart, "s2");

        // A delayed exit from the original process must not remove its replacement.
        reg.Unregister(200, ChildStart);
        // Only the latest start time reaps: probe with the NEW start matches.
        var killed = new List<int>();
        Assert.Equal(1, Make(Alive((200, newStart)), killed.Add, (300, OwnerBStart)).ReapOrphans());
        Assert.Equal(200, Assert.Single(killed));
    }

    [Fact]
    public void ReapOrphans_NoFile_ReturnsZero()
    {
        Assert.Equal(0, Make(Alive(), _ => Assert.Fail("nothing to kill"), (100, OwnerAStart)).ReapOrphans());
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("[123, \"invalid\", false]")]
    [InlineData("{\"not\":\"an array\"}")]
    [InlineData("invalid json")]
    public void ReapOrphans_InvalidState_DoesNotProbeOrKill(string json)
    {
        File.WriteAllText(_path, json);
        var registry = Make(_ => throw new InvalidOperationException("invalid entry must not be probed"),
            _ => Assert.Fail("invalid entry must not be killed"), (100, OwnerAStart));
        Assert.Equal(0, registry.ReapOrphans());
        // The same invalid file must not prevent future launches either.
        Assert.Equal(0, registry.ReapOrphans());
    }

    [Fact]
    public void ReapOrphans_InvalidNeighbors_PreservesLiveOwnerAndReapsValidOrphan()
    {
        var live = new RpcChildRegistry.Entry(200, ChildStart.Ticks, "live", 100, OwnerAStart.Ticks);
        var orphan = new RpcChildRegistry.Entry(201, ChildStart.Ticks, "orphan", 101, OwnerBStart.Ticks);
        var invalidTime = orphan with { Pid = 202, StartTimeUtcTicks = long.MinValue };
        var invalidPid = orphan with { Pid = -1 };
        File.WriteAllText(_path, "[null,{\"Pid\":\"invalid\"}," + string.Join(',',
            new[] { live, orphan, invalidTime, invalidPid }.Select(e => JsonSerializer.Serialize(e))) + "]");
        var killed = new List<int>();
        var registry = Make(Alive((100, OwnerAStart), (200, ChildStart), (201, ChildStart)), killed.Add, (300, OwnerBStart));
        Assert.Equal(1, registry.ReapOrphans());
        Assert.Equal(201, Assert.Single(killed));
        Assert.Equal(live, Assert.Single(JsonSerializer.Deserialize<List<RpcChildRegistry.Entry>>(File.ReadAllText(_path))!));
    }

    [Fact]
    public void ReapOrphans_OversizedOrUnreadableFile_DegradesWithoutKilling()
    {
        File.WriteAllText(_path, new string(' ', 1024 * 1024 + 1));
        var registry = Make(_ => throw new InvalidOperationException("must not probe"),
            _ => Assert.Fail("must not kill"), (100, OwnerAStart));
        Assert.Equal(0, registry.ReapOrphans());
        File.Delete(_path);
        Directory.CreateDirectory(_path);
        try
        {
            Assert.Equal(0, registry.ReapOrphans());
        }
        finally
        {
            Directory.Delete(_path);
        }
    }

    [Fact]
    public void Unregister_LockTimeout_NextAdmissionReclaimsOnlyExactExitedChild()
    {
        var owner = Make(Alive(), null, (100, OwnerAStart));
        Assert.True(owner.Register(200, ChildStart, "exited"));
        Assert.True(owner.Register(201, ChildStart.AddSeconds(1), "reused"));
        using (File.Open(_path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            owner.Unregister(200, ChildStart);
            owner.Unregister(201, ChildStart);
        }
        Assert.Contains("exited", File.ReadAllText(_path), StringComparison.Ordinal);
        Assert.True(owner.Register(202, ChildStart, "new"));
        var entries = JsonSerializer.Deserialize<List<RpcChildRegistry.Entry>>(File.ReadAllText(_path))!;
        Assert.Equal(["reused", "new"], entries.Select(e => e.SessionId));
    }

    [Fact]
    public void Unregister_ReusedOwnerPid_CannotRemovePreviousOwnersChild()
    {
        Make(Alive(), null, (100, OwnerAStart)).Register(200, ChildStart, "old");
        Make(Alive(), null, (100, OwnerBStart)).Unregister(200, ChildStart);
        Assert.Equal(1, Make(Alive((200, ChildStart)), null, (300, OwnerBStart)).ReapOrphans());
    }

    [Fact]
    public void ReapOrphans_InaccessibleOwner_PreservesEntryWithoutProbingChild()
    {
        Make(Alive(), null, (100, OwnerAStart)).Register(200, ChildStart, "old");
        var registry = Make(pid =>
        {
            Assert.Equal(100, pid);
            throw new UnauthorizedAccessException();
        }, _ => Assert.Fail("must not kill"), (300, OwnerBStart));
        Assert.Equal(0, registry.ReapOrphans());
        Assert.Equal(1, Make(Alive((200, ChildStart)), null, (300, OwnerBStart)).ReapOrphans());
    }

    [Fact]
    public async Task ConcurrentSidecars_PreserveIndependentRegistrations()
    {
        var owners = Enumerable.Range(1, 12).Select(i => Make(Alive(), null, (i, OwnerAStart))).ToArray();
        await Task.WhenAll(owners.Select((registry, i) =>
            Task.Run(() => registry.Register(200 + i, ChildStart, "same"), TestContext.Current.CancellationToken)));
        var entries = JsonSerializer.Deserialize<List<RpcChildRegistry.Entry>>(File.ReadAllText(_path))!;
        Assert.Equal(Enumerable.Range(200, owners.Length), entries.Select(e => e.Pid).Order());
    }

    [Fact]
    public void ManagedProfiles_RejectCopiedRegistryAndRecoverIndependently()
    {
        using var fixture = new ManagedLaunchFixture();
        var alpha = fixture.Profile("alpha");
        var beta = fixture.Profile("beta");
        var pathA = RpcChildRegistry.ManagedPath(alpha);
        var pathB = RpcChildRegistry.ManagedPath(beta);
        new RpcChildRegistry(owner: (100, OwnerAStart), profile: alpha).Register(200, ChildStart, "shared");
        var original = File.ReadAllText(pathA);
        File.Copy(pathA, pathB);
        var foreign = new RpcChildRegistry(startTimeProbe: _ => throw new Xunit.Sdk.XunitException("foreign probe"),
            kill: _ => Assert.Fail("foreign kill"), profile: beta);
        Assert.Equal(0, foreign.ReapOrphans());
        foreign.Register(201, ChildStart, "shared");
        Assert.Equal(original, File.ReadAllText(pathB));

        File.WriteAllText(pathB, original.Replace(ManagedLaunchFixture.RuntimeId, "other", StringComparison.Ordinal)
            .Replace("alpha", "beta", StringComparison.Ordinal));
        Assert.Equal(0, foreign.ReapOrphans());
        File.Delete(pathB);
        new RpcChildRegistry(owner: (101, OwnerBStart), profile: beta).Register(201, ChildStart, "shared");
        var killed = new List<int>();
        var probe = Alive((200, ChildStart), (201, ChildStart));
        Assert.Equal(1, new RpcChildRegistry(startTimeProbe: probe, kill: killed.Add, profile: beta).ReapOrphans());
        Assert.Equal(201, Assert.Single(killed));
        Assert.Equal(original, File.ReadAllText(pathA));
        Assert.Equal(1, new RpcChildRegistry(startTimeProbe: probe, kill: killed.Add, profile: alpha).ReapOrphans());
        Assert.Equal(200, killed.Last());
    }

    [Fact]
    public void ManagedLaunch_WithoutMatchingSelection_HasNoOperatorRegistry()
    {
        using var fixture = new ManagedLaunchFixture();
        var settings = ManagedLaunchFixture.Settings("alpha");
        Assert.Null(RpcChildRegistry.ForLaunch(settings, new PiLaunchContextResolver()));
        Assert.Null(RpcChildRegistry.ForLaunch(settings, new PiLaunchContextResolver(fixture.Selection("beta"))));
    }

    [Fact]
    public void ReapOrphans_NearbyChildStartTime_DoesNotAuthorizeKill()
    {
        Make(Alive(), null, (100, OwnerAStart)).Register(200, ChildStart, "session");
        var registry = Make(Alive((200, ChildStart.AddSeconds(1))), _ => Assert.Fail("reused PID"), (101, OwnerBStart));
        Assert.Equal(0, registry.ReapOrphans());
    }

    /// <summary>A start-time probe from a fixed alive-set; unknown pid → null.</summary>
    private static Func<int, DateTime?> Alive(params (int Pid, DateTime Start)[] live)
    {
        var map = live.ToDictionary(x => x.Pid, x => x.Start);
        return pid => map.TryGetValue(pid, out var start) ? start : null;
    }
}
