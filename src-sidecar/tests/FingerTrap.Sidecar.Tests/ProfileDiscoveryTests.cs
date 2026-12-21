using System.Text.Json;
using FingerTrap.Sidecar.Runtime;
using FingerTrap.Sidecar.Sessions;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed class ProfileDiscoveryTests : IDisposable
{
    private readonly string _app = Directory.CreateTempSubdirectory("ft-discovery-").FullName;
    private string Workspace => Path.Combine(_app, "shared");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private RuntimeProfile Profile(string id, string runtimeId = "pi-0.85.1-psmfd.1") =>
        RuntimeProfile.Parse(JsonSerializer.SerializeToElement(new
        {
            version = 1, id, runtimeId, credentialRefs = Array.Empty<object>(),
        }), _app);

    private static string WriteSession(string root, string cwd, string id, string name, string? parentSession = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name));
        var file = Path.Combine(directory.FullName, id + ".jsonl");
        File.WriteAllLines(file, [
            JsonSerializer.Serialize(new { type = "session", version = 3, id, cwd, parentSession }),
            JsonSerializer.Serialize(new { type = "session_info", name }),
        ]);
        return file;
    }

    [Fact]
    public async Task ExplicitSessionDirectory_IncludesFlatAndNestedFilesWithoutAmbiguousIds()
    {
        var profile = Profile("alpha");
        WriteSession(profile.SessionsDir, Workspace, "flat", ".");
        WriteSession(profile.SessionsDir, Workspace, "nested", "workspace");
        WriteSession(profile.SessionsDir, _app, "other", ".");
        var discovery = new ProfileDiscovery(profile, Workspace);
        var rows = await discovery.ListSessionsAsync(Token);
        Assert.Equal(["flat", "nested"], rows.Select(row => row.Id).Order(StringComparer.Ordinal));

        WriteSession(profile.SessionsDir, Workspace, "flat", "workspace");
        await Assert.ThrowsAsync<InvalidDataException>(() => discovery.ListSessionsAsync(Token));
    }

    [Fact]
    public async Task ParentMustBelongToTheListedWorkspaceAndProfile()
    {
        var alpha = Profile("alpha");
        var foreign = WriteSession(Profile("beta").SessionsDir, Workspace, "parent", "private");
        WriteSession(alpha.SessionsDir, Workspace, "child", "child", foreign);
        var result = await new ProfileDiscovery(alpha, Workspace).ListSessionsAsync(Token);
        Assert.Null(Assert.Single(result).ParentSessionPath);
    }

    private static string WriteManifest(RuntimeProfile profile, string repo, string id, string marker)
    {
        var folder = Directory.CreateDirectory(profile.WorktreeManifestsDir);
        var path = Path.Combine(folder.FullName, marker + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            v = 1, sessionId = id, repo, worktreePath = Path.Combine(repo, ".worktrees", profile.WorktreeName(id)),
            branch = marker, pid = 1,
        }));
        return path;
    }

    [Fact]
    public async Task SharedCasesUseOnlySelectedFilesAcrossConcurrentListingsAndRestart()
    {
        var fixture = SessionIsolationTests.LoadFixture();
        foreach (var entry in fixture.Entries)
        {
            var root = Path.Combine(_app, entry.Root.Replace('/', Path.DirectorySeparatorChar));
            var cwd = Path.Combine(_app, entry.Workspace);
            WriteSession(root, cwd, entry.Id, entry.Marker);
            if (entry.Root != "operator")
            {
                WriteManifest(Profile(entry.Root.Split('/')[1], fixture.RuntimeId), cwd, entry.Id, entry.Marker);
            }
        }

        async Task CheckAsync(SessionIsolationTests.Case scenario)
        {
            await Task.Yield();
            if (scenario.Profile is null)
            {
                var control = new SessionStore(Path.Combine(_app, "operator"));
                Assert.Equal(scenario.Result, Assert.Single((await control.ListAsync(Token)).Sessions).Name);
                return;
            }

            if (scenario.Read is null)
            {
                Assert.Throws<ArgumentException>(() => Profile(scenario.Profile, fixture.RuntimeId));
                return;
            }

            var profile = Profile(scenario.Profile, fixture.RuntimeId);
            var opened = new List<string>();
            var discovery = new ProfileDiscovery(profile, Workspace, opened.Add);
            if (scenario.Result == "missing-root")
            {
                await Assert.ThrowsAnyAsync<IOException>(() => discovery.ListSessionsAsync(Token));
                await Assert.ThrowsAnyAsync<IOException>(() => discovery.ListWorktreesAsync(Token));
                Assert.Empty(opened);
                Assert.False(Directory.Exists(profile.Root));
                return;
            }

            var sessions = await discovery.ListSessionsAsync(Token);
            Assert.All(sessions, row => Assert.Equal(Workspace, row.Cwd));
            var session = Assert.Single(sessions, row => row.Id == fixture.SessionId);
            Assert.Equal(scenario.Result, session.Name);
            Assert.True(session.CwdMissing);
            var manifests = await discovery.ListWorktreesAsync(Token);
            Assert.All(manifests, row => Assert.Equal(Workspace, row.Repo));
            Assert.Equal(scenario.Result, Assert.Single(manifests, row => row.SessionId == fixture.SessionId).Branch);
            var expected = fixture.Entries.Where(e => e.Root == scenario.Read).SelectMany(e => new[]
            {
                Path.Combine(profile.SessionsDir, e.Marker, e.Id + ".jsonl"),
                Path.Combine(profile.WorktreeManifestsDir, e.Marker + ".json"),
            });
            Assert.Equal(expected.Order(StringComparer.Ordinal), opened.Order(StringComparer.Ordinal));
        }

        await Task.WhenAll(fixture.Cases.Select(CheckAsync));
        await Task.WhenAll(fixture.Cases.Select(CheckAsync));
    }

    [Fact]
    public async Task LocalParentIsPreservedAndDuplicatesFailClosed()
    {
        var profile = Profile("alpha");
        var parent = WriteSession(profile.SessionsDir, Workspace, "one", "parent");
        WriteSession(profile.SessionsDir, Workspace, "two", "child", parent);
        var discovery = new ProfileDiscovery(profile, Workspace);
        var rows = await discovery.ListSessionsAsync(Token);
        Assert.Equal(parent, Assert.Single(rows, row => row.Id == "two").ParentSessionPath);
        WriteSession(profile.SessionsDir, Workspace, "one", "duplicate");
        await Assert.ThrowsAsync<InvalidDataException>(() => discovery.ListSessionsAsync(Token));
        WriteManifest(profile, Workspace, "one", "first");
        WriteManifest(profile, Workspace, "one", "duplicate");
        await Assert.ThrowsAsync<InvalidDataException>(() => discovery.ListWorktreesAsync(Token));
    }

    [Fact]
    public async Task MalformedVersionsAreSkippedAndOversizedRecordsAreRejected()
    {
        var profile = Profile("alpha");
        var session = WriteSession(profile.SessionsDir, Workspace, "one", "session");
        var manifest = WriteManifest(profile, Workspace, "one", "manifest");
        File.WriteAllText(session, """{"type":"session","version":3.1}""");
        File.WriteAllText(manifest, """{"v":1e30}""");
        var discovery = new ProfileDiscovery(profile, Workspace);
        Assert.Empty(await discovery.ListSessionsAsync(Token));
        Assert.Empty(await discovery.ListWorktreesAsync(Token));
        using (var stream = File.OpenWrite(session)) stream.SetLength(8 * 1024 * 1024 + 1);
        using (var stream = File.OpenWrite(manifest)) stream.SetLength(64 * 1024 + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => discovery.ListSessionsAsync(Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => discovery.ListWorktreesAsync(Token));
    }

    [Fact]
    public async Task ManifestCannotRedirectWorktreeOutsideTheSelectedWorkspace()
    {
        var profile = Profile("alpha");
        var path = WriteManifest(profile, Workspace, "s-42", "redirect");
        File.WriteAllText(path, File.ReadAllText(path).Replace("ft-5-alpha-s-42", "../outside", StringComparison.Ordinal));
        var discovery = new ProfileDiscovery(profile, Workspace);
        await Assert.ThrowsAsync<InvalidDataException>(() => discovery.ListWorktreesAsync(Token));
    }

    [Fact]
    public async Task LinkedDirectoriesAndManifestFilesFailBeforeOpening()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links requires Windows privileges.");
        var profile = Profile("alpha");
        var other = Profile("beta");
        Directory.CreateDirectory(profile.SessionsDir);
        Directory.CreateDirectory(profile.WorktreeManifestsDir);
        var session = WriteSession(other.SessionsDir, Workspace, "one", "foreign");
        Directory.CreateSymbolicLink(Path.Combine(profile.SessionsDir, "alias"), Path.GetDirectoryName(session)!);
        var manifest = WriteManifest(other, Workspace, "one", "manifest");
        File.CreateSymbolicLink(Path.Combine(profile.WorktreeManifestsDir, "alias.json"), manifest);
        var opened = new List<string>();
        var discovery = new ProfileDiscovery(profile, Workspace, opened.Add);
        await Assert.ThrowsAnyAsync<IOException>(() => discovery.ListSessionsAsync(Token));
        await Assert.ThrowsAnyAsync<IOException>(() => discovery.ListWorktreesAsync(Token));
        Assert.Empty(opened);
    }

    [Fact]
    public async Task HardLinkedSessionIsRejected()
    {
        var profile = Profile("alpha");
        var source = WriteSession(Profile("beta").SessionsDir, Workspace, "one", "foreign");
        var target = WriteSession(profile.SessionsDir, Workspace, "one", "alias");
        File.Delete(target);
        await TestHardLink.CreateAsync(source, target, Token);
        var discovery = new ProfileDiscovery(profile, Workspace);
        await Assert.ThrowsAnyAsync<IOException>(() => discovery.ListSessionsAsync(Token));
    }

    [Fact]
    public async Task RejectsExcessManifestsAndHonorsCancellation()
    {
        var profile = Profile("alpha");
        var discovery = new ProfileDiscovery(profile, Workspace);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ListSessionsAsync(cancelled.Token));
        Directory.CreateDirectory(profile.WorktreeManifestsDir);
        for (var i = 0; i <= SessionStore.DefaultDeepParseCap; i++)
        {
            File.WriteAllText(Path.Combine(profile.WorktreeManifestsDir, $"{i}.json"), "{}");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => discovery.ListWorktreesAsync(Token));
    }

    [Fact]
    public async Task RechecksParentDirectoryBeforeOpening()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links requires Windows privileges.");
        var profile = Profile("alpha");
        var local = WriteSession(profile.SessionsDir, Workspace, "one", "local");
        var foreign = WriteSession(Profile("beta").SessionsDir, Workspace, "one", "foreign");
        var discovery = new ProfileDiscovery(profile, Workspace, path =>
        {
            Assert.Equal(local, path);
            var parent = Path.GetDirectoryName(local)!;
            Directory.Delete(parent, recursive: true);
            Directory.CreateSymbolicLink(parent, Path.GetDirectoryName(foreign)!);
        });

        await Assert.ThrowsAnyAsync<IOException>(() => discovery.ListSessionsAsync(Token));
    }

    [Fact]
    public async Task SiblingManifestCannotClaimAnotherProfilesWorktree()
    {
        var alpha = Profile("alpha");
        var beta = Profile("beta");
        var path = WriteManifest(alpha, Workspace, "s-42", "alpha");
        var other = WriteManifest(beta, Workspace, "s-42", "beta");
        Assert.Equal("ft-5-alpha-s-42", alpha.WorktreeName("s-42"));
        Assert.NotEqual(Profile("a-b").WorktreeName("c"), Profile("a").WorktreeName("b-c"));
        File.Copy(path, other, overwrite: true);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new ProfileDiscovery(beta, Workspace).ListWorktreesAsync(Token));
        var records = await new ProfileDiscovery(alpha, Workspace).ListWorktreesAsync(Token);
        Assert.Equal("alpha", Assert.Single(records).Branch);
    }

    [Fact]
    public async Task BareLegacyManifestDoesNotHideAQualifiedWorktree()
    {
        var profile = Profile("alpha");
        var legacy = WriteManifest(profile, Workspace, "s-42", "old");
        File.WriteAllText(legacy, File.ReadAllText(legacy).Replace(
            profile.WorktreeName("s-42"), "s-42", StringComparison.Ordinal));
        WriteManifest(profile, Workspace, "s-42", "current");

        var records = await new ProfileDiscovery(profile, Workspace).ListWorktreesAsync(Token);

        Assert.Equal("current", Assert.Single(records).Branch);
        Assert.True(File.Exists(legacy));
    }

    public void Dispose() => Directory.Delete(_app, recursive: true);
}
