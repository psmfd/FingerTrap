using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FingerTrap.Sidecar.PiRpc;
using FingerTrap.Sidecar.Runtime;
using FingerTrap.Sidecar.Sessions;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed partial class ManagedSessionBrowserTests
{
    private const string Pane = "same-pane";

    [Fact]
    public async Task OfflinePane_RebindsAfterCommitWithoutReplayOrEarlyAcknowledgement()
    {
        var source = Environment.GetEnvironmentVariable("FT_TEST_PI_RPC_RECEIVER");
        Assert.SkipWhen(string.IsNullOrEmpty(source) || OperatingSystem.IsWindows(),
            "Requires the Pi #88 receiver and Unix Node 24 launcher.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        var token = budget.Token;
        using var fixture = new ManagedLaunchFixture();
        var nodeDir = InstallPaneFixture(fixture, source!);
        var options = new RpcPaneSpawnOptions(fixture.Cwd, null, null);

        RpcPaneService Service(string profile)
        {
            var selection = fixture.Selection(profile) with { ToolDirectories = [nodeDir] };
            return new RpcPaneService(ManagedLaunchFixture.Settings(profile),
                launchResolver: new PiLaunchContextResolver(selection));
        }

        ManagedSessionBrowser Browser(string profile) =>
            new(new ProfileDiscovery(fixture.Profile(profile), fixture.Cwd));

        async Task<ManagedSessionHistory> SeedAsync(string profile)
        {
            var directory = Directory.CreateDirectory(Path.Combine(fixture.Profile(profile).SessionsDir, "shared"));
            var timestamp = DateTimeOffset.UnixEpoch;
            var header = new { type = "session", version = 3, id = "shared", cwd = fixture.Cwd, timestamp };
            var message = new { role = "user", content = profile, timestamp = 1 };
            var entry = new { type = "message", id = "one", parentId = (string?)null, timestamp, message };
            File.WriteAllLines(Path.Combine(directory.FullName, "history.jsonl"),
                [JsonSerializer.Serialize(header), JsonSerializer.Serialize(entry)]);
            var browser = Browser(profile);
            var row = Assert.Single((await browser.ListAsync(token)).Sessions);
            return await browser.TakeHistoryAsync(row.SessionRef!, token);
        }

        await using var alpha = Service("alpha");
        await using var beta = Service("beta");
        var exit = new PaneExit();
        var siblingExit = new PaneExit();
        alpha.AttachSink(exit);
        beta.AttachSink(siblingExit);
        await alpha.SpawnAsync(Pane, options, token);
        await beta.SpawnAsync(Pane, options, token);
        var sibling = Guid.NewGuid();
        var siblingRead = await BindPaneAsync(beta, sibling, await SeedAsync("beta"), token);
        await CheckPaneAsync(beta, sibling, siblingRead, ["beta"], token);

        var original = Guid.NewGuid();
        var intent = new ContinuationIntent(Guid.NewGuid(), "Offline turn");
        var proposal = await TransferPaneAsync(alpha, original, await SeedAsync("alpha"), intent, token);
        var committed = await proposal.SaveContinuationAsync(token);
        Assert.Equal(intent.SessionId.ToString("D"), committed);
        // Drop the writer after the atomic move but before clearing the journal.
        await Assert.ThrowsAsync<PiProcessExitedException>(() =>
            alpha.SendCommandAsync(Pane, "crash", JsonSerializer.Serialize(new { generation = original }), token));
        Assert.NotEqual(0, await exit.Code.WaitAsync(token));
        await CheckPaneAsync(beta, sibling, siblingRead, ["beta"], token);

        var restart = Browser("alpha");
        var pending = Assert.IsType<ContinuationRecovery>(await restart.RecoverAsync(token));
        Assert.True(pending.Published);
        Assert.Equal(intent.SessionId, pending.Record.SessionId);
        async Task<Func<CancellationToken, Task>> RebindAsync(Guid generation)
        {
            // Only the journal and a fresh host listing survive the interruption.
            var rows = (await restart.ListAsync(token)).Sessions;
            Assert.Equal(2, rows.Count);
            var row = rows.Single(item => item.Id == pending.Record.SessionId.ToString("D"));
            var history = await restart.TakeHistoryAsync(row.SessionRef!, token);
            Assert.Equal(pending.Record.Digest, history.Digest);
            await alpha.SpawnAsync(Pane, options, token);
            return await BindPaneAsync(alpha, generation, history, token);
        }

        // Invalidate the first replacement before accepting its read. Retire the
        // process and retry with a new generation, without publishing again.
        var retired = Guid.NewGuid();
        var failedExit = new PaneExit();
        alpha.AttachSink(failedExit);
        var failed = await RebindAsync(retired);
        await restart.ListAsync(token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CheckPaneAsync(alpha, retired, failed, ["alpha", "Offline turn"], token));
        await alpha.KillAsync(Pane, token);
        Assert.Equal(0, await failedExit.Code.WaitAsync(token));
        Assert.Equal(pending, await restart.RecoverAsync(token));

        var replacementExit = new PaneExit();
        alpha.AttachSink(replacementExit);
        var replacement = Guid.NewGuid();
        var read = await RebindAsync(replacement);
        foreach (var generation in new[] { original, retired })
        {
            var stale = await alpha.SendCommandAsync(Pane, "get_messages",
                JsonSerializer.Serialize(new { generation }), token);
            Assert.False(stale.Success);
        }
        var replay = await alpha.SendCommandAsync(Pane, "turn",
            JsonSerializer.Serialize(new { generation = replacement }), token);
        Assert.False(replay.Success);
        Assert.Equal(pending, await restart.RecoverAsync(token));
        await CheckPaneAsync(alpha, replacement, read, ["alpha", "Offline turn"], token);
        await restart.AcknowledgeAsync(pending, token);
        Assert.Null(await restart.RecoverAsync(token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restart.AcknowledgeAsync(pending, token));
        await CheckPaneAsync(alpha, replacement, read, ["alpha", "Offline turn"], token);
        await CheckPaneAsync(beta, sibling, siblingRead, ["beta"], token);
        Assert.Equal(2, (await restart.ListAsync(token)).Sessions.Count);
        Assert.Single(Directory.GetFiles(fixture.Profile("alpha").SessionsDir, "*.ft-continuation"));

        // DisposeAsync can return before the exit pump finishes unregistering.
        // Wait for both notifications before deleting the application root.
        await Task.WhenAll(alpha.KillAsync(Pane, token), beta.KillAsync(Pane, token));
        Assert.Equal(0, await replacementExit.Code.WaitAsync(token));
        Assert.Equal(0, await siblingExit.Code.WaitAsync(token));
        foreach (var id in new[] { "alpha", "beta" })
            Assert.Equal("[]", File.ReadAllText(RpcChildRegistry.ManagedPath(fixture.Profile(id))));
    }

    private static async Task CheckPaneAsync(RpcPaneService pane, Guid generation,
        Func<CancellationToken, Task> check, string[] expected, CancellationToken token)
    {
        await check(token);
        var result = await pane.SendCommandAsync(Pane, "get_messages", JsonSerializer.Serialize(new { generation }), token);
        await check(token);
        Assert.True(result.Success);
        using var doc = JsonDocument.Parse(result.DataJson!);
        Assert.Equal(generation, doc.RootElement.GetProperty("generation").GetGuid());
        Assert.Equal(expected, doc.RootElement.GetProperty("messages").EnumerateArray()
            .Select(message => message.GetProperty("content").GetString()));
    }

    private static async Task<Func<CancellationToken, Task>> BindPaneAsync(RpcPaneService pane, Guid generation,
        ManagedSessionHistory history, CancellationToken token)
    {
        var preflight = await TransferPaneAsync(pane, generation, history, null, token);
        return await preflight.BindReaderAsync(token);
    }

    private static async Task<HistoryPreflight> TransferPaneAsync(RpcPaneService pane, Guid generation,
        ManagedSessionHistory history, ContinuationIntent? intent, CancellationToken token)
    {
        using var reply = new MemoryStream();
        using var request = new PanePipe(pane, generation, history.SessionId, intent is not null, reply);
        return await history.TransferAsync(request, reply, token, intent);
    }

    // Only the tiny synthetic frames travel in test RPC. No path or resume override.
    private sealed class PanePipe(RpcPaneService pane, Guid generation, string sessionId, bool turn,
        MemoryStream reply) : MemoryStream
    {
        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            var command = JsonSerializer.Serialize(new { generation, sessionId, frame = ToArray() });
            var result = await pane.SendCommandAsync(Pane, turn ? "turn" : "bind", command, cancellationToken);
            Assert.True(result.Success, result.Error);
            reply.Write(Encoding.UTF8.GetBytes(result.DataJson!));
            reply.Position = 0;
        }
    }

    private sealed class PaneExit : IRpcPaneSink
    {
        private readonly TaskCompletionSource<int> _code = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> Code => _code.Task;
        public Task PublishEventAsync(string sessionId, string? eventType, string json, bool truncated) => Task.CompletedTask;
        public Task PublishExitAsync(string sessionId, int exitCode, string stderrTail)
        {
            if (sessionId == Pane) _code.TrySetResult(exitCode);
            return Task.CompletedTask;
        }
    }

    private static string InstallPaneFixture(ManagedLaunchFixture fixture, string source)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var nodeDir = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .First(dir => Path.IsPathFullyQualified(dir) && File.Exists(Path.Combine(dir, "node")));
        const string name = "pane.mjs";
        var path = Path.Combine(fixture.ArtifactRoot, name);
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, name));
        File.WriteAllText(path, "#!/usr/bin/env node\nconst source = " +
            JsonSerializer.Serialize(Path.GetFullPath(source)) + ";\n" + script);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        fixture.Descriptor["executable"] = name;
        fixture.Descriptor["files"]!.AsArray().Add(new JsonObject
        {
            ["path"] = name, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
        });
        fixture.SaveDescriptor();
        return nodeDir;
    }
}
