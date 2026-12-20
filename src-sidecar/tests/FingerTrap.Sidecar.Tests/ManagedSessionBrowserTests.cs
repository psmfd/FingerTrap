using FingerTrap.Sidecar.Abstractions;
using FingerTrap.Sidecar.Ipc;
using FingerTrap.Sidecar.Runtime;
using FingerTrap.Sidecar.Sessions;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed class ManagedSessionBrowserTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UnknownReferenceCannotStartAnOperatorPane()
    {
        var pty = Substitute.For<IPtyService>();
        using var surface = new RpcSurface(pty);
        var request = JsonConvert.DeserializeObject<PtySpawnRequest>(
            """{"sessionId":"test","kind":"pi","cols":80,"rows":24,"sessionRef":"unknown"}""")!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => surface.PtySpawnAsync(request, Token));
        Assert.Empty(pty.ReceivedCalls());
    }
    private readonly string _app = Directory.CreateTempSubdirectory("ft-managed-browser-").FullName;

    private (ManagedSessionBrowser Browser, string File) Create(string id, string runtime = "pi-1")
    {
        var profile = RuntimeProfile.Parse(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            version = 1, id, runtimeId = runtime, credentialRefs = Array.Empty<object>(),
        }), _app);
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(profile.SessionsDir, "shared")).FullName,
            "history.jsonl");
        File.WriteAllText(path, JsonConvert.SerializeObject(new
        {
            type = "session", version = 3, id = "s-42", cwd = _app,
        }));
        return (new ManagedSessionBrowser(new ProfileDiscovery(profile, _app)), path);
    }

    [Fact]
    public async Task RefreshRestartAndOtherContextsInvalidateReferences()
    {
        var (alpha, file) = Create("alpha");
        var (beta, _) = Create("beta");
        var child = Path.Combine(Path.GetDirectoryName(file)!, "child.jsonl");
        File.WriteAllText(child, JsonConvert.SerializeObject(new
        {
            type = "session", version = 3, id = "child", cwd = _app, parentSession = file,
        }));
        var result = await alpha.ListAsync(Token);
        var reference = result.Sessions.Single(row => row.Id == "s-42").SessionRef!;
        Assert.Equal(reference, result.Sessions.Single(row => row.Id == "child").ParentSessionRef);
        Assert.DoesNotContain("history.jsonl", JsonConvert.SerializeObject(result), StringComparison.Ordinal);
        await alpha.ValidateAsync(reference, Token);
        var other = Assert.Single((await beta.ListAsync(Token)).Sessions).SessionRef!;
        await beta.ValidateAsync(other, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => beta.ValidateAsync(reference, Token));
        await alpha.ListAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => alpha.ValidateAsync(reference, Token));
        var restarted = Create("beta").Browser;
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ValidateAsync(other, Token));
        await restarted.ValidateAsync(Assert.Single((await restarted.ListAsync(Token)).Sessions).SessionRef!, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create("beta", "pi-2").Browser.ValidateAsync(other, Token));
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("edit")]
    [InlineData("link")]
    [InlineData("missing")]
    public async Task ChangedFileCannotBeResumed(string change)
    {
        Assert.SkipWhen(change == "link" && OperatingSystem.IsWindows(), "Symbolic links require privileges.");
        var (browser, file) = Create("alpha");
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        switch (change)
        {
            case "replace":
                File.Copy(file, file + ".new");
                File.Move(file + ".new", file, overwrite: true);
                break;
            case "edit":
                File.AppendAllText(file, "\n{}");
                break;
            case "link":
                File.Move(file, file + ".old");
                File.CreateSymbolicLink(file, file + ".old");
                break;
            case "missing":
                File.Delete(file);
                break;
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ValidateAsync(reference, Token));
        Assert.DoesNotContain(_app, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BothPanesRefuseManagedResumeBeforeDispatch()
    {
        var (browser, file) = Create("alpha");
        var pty = Substitute.For<IPtyService>();
        using var surface = new RpcSurface(pty, managedBrowser: browser);
        var row = Assert.Single((await surface.SessionsListAsync(Token)).Sessions);
        Assert.Null(row.SessionPath);
        Assert.NotNull(row.SessionRef);
        Assert.Empty((await surface.WorktreesListAsync(Token)).Records);

        async Task CheckAsync(string? path, string? reference, string reason)
        {
            var terminal = await Assert.ThrowsAsync<InvalidOperationException>(() => surface.PtySpawnAsync(
                new PtySpawnRequest("test", null, null, 80, 24, null, "pi", path, reference), Token));
            var native = await Assert.ThrowsAsync<InvalidOperationException>(() => surface.RpcSpawnAsync(
                new RpcSpawnRequest("test", SessionPath: path, SessionRef: reference), Token));
            Assert.Contains(reason, terminal.Message, StringComparison.Ordinal);
            Assert.Equal(terminal.Message, native.Message);
        }

        await CheckAsync(file, null, "cannot accept paths");
        await CheckAsync(file, row.SessionRef, "Invalid managed");
        await CheckAsync(null, "forged", "unavailable");
        await CheckAsync(null, row.SessionRef, "not enabled");
        await surface.SessionsListAsync(Token);
        await CheckAsync(null, row.SessionRef, "unavailable");
        Assert.Empty(pty.ReceivedCalls());
    }

    [Fact]
    public async Task WireListingNeverReturnsFilePathsAndBothRequestsRetainTheReference()
    {
        var (browser, _) = Create("alpha");
        var pty = Substitute.For<IPtyService>();
        using var surface = new RpcSurface(pty, managedBrowser: browser);
        var (client, server) = RpcSurfaceRoundTripTests.CreateConnectedPair(surface);
        using (server)
        using (client)
        {
            var result = await client.InvokeAsync<SessionsListResult>("sessions/list");
            var row = Assert.Single(result.Sessions);
            Assert.Null(row.SessionPath);
            Assert.NotNull(row.SessionRef);
            foreach (var method in new[] { "pty/spawn", "rpc/spawn" })
            {
                var request = new { sessionId = "pane", sessionRef = row.SessionRef, kind = "pi", cols = 80, rows = 24 };
                var error = await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(
                    () => client.InvokeWithParameterObjectAsync(method, request, Token));
                Assert.Contains("not enabled", error.Message, StringComparison.Ordinal);
            }
        }
        Assert.Empty(pty.ReceivedCalls());
    }

    public void Dispose() => Directory.Delete(_app, recursive: true);
}
