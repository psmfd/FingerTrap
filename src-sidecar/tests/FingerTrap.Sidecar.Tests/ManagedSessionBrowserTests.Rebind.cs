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
    public Task OfflinePane_RebindsAfterCommitWithoutReplayOrEarlyAcknowledgement() =>
        CheckRebindAsync(false);

    [Fact]
    public Task CompleteTurn_RebindsAfterCommitWithoutReplay() => CheckRebindAsync(true);

    private static async Task CheckRebindAsync(bool complete)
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
        string Wire(Guid generation) => complete ? generation.ToString("D") : Pane;
        var original = Guid.NewGuid();
        var sibling = Guid.NewGuid();
        var exit = new PaneExit(Wire(original));
        var siblingExit = new PaneExit(Wire(sibling));
        alpha.AttachSink(exit);
        beta.AttachSink(siblingExit);
        await alpha.SpawnAsync(Wire(original), options, token);
        await beta.SpawnAsync(Wire(sibling), options, token);
        var siblingRead = await BindPaneAsync(beta, sibling, await SeedAsync("beta"), token);
        await CheckPaneAsync(beta, sibling, siblingRead, ["beta"], token);

        string[] expected = complete ? ["alpha", "Offline turn", "Offline reply"] : ["alpha", "Offline turn"];
        var intent = new ContinuationIntent(Guid.NewGuid(), "Offline turn",
            complete ? new AssistantTarget("faux", "faux-1") : null);
        var proposal = await TransferPaneAsync(alpha, original, await SeedAsync("alpha"), intent, token);
        var committed = await proposal.SaveContinuationAsync(token);
        Assert.Equal(intent.SessionId.ToString("D"), committed);
        // Drop the writer after the atomic move but before clearing the journal.
        await Assert.ThrowsAsync<PiProcessExitedException>(() =>
            alpha.SendCommandAsync(Wire(original), "crash", JsonSerializer.Serialize(new { generation = original }), token));
        var writerCode = await exit.Code.WaitAsync(token);
        Assert.NotEqual(0, writerCode);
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
            await alpha.SpawnAsync(Wire(generation), options, token);
            return await BindPaneAsync(alpha, generation, history, token);
        }

        // Invalidate the first replacement before accepting its read. Retire the
        // process and retry with a new generation, without publishing again.
        var retired = Guid.NewGuid();
        var failedExit = new PaneExit(Wire(retired));
        alpha.AttachSink(failedExit);
        var failed = await RebindAsync(retired);
        await restart.ListAsync(token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CheckPaneAsync(alpha, retired, failed, expected, token));
        await alpha.KillAsync(Wire(retired), token);
        Assert.Equal(0, await failedExit.Code.WaitAsync(token));
        Assert.Equal(pending, await restart.RecoverAsync(token));

        var replacement = Guid.NewGuid();
        var replacementExit = new PaneExit(Wire(replacement));
        alpha.AttachSink(replacementExit);
        var read = await RebindAsync(replacement);
        foreach (var generation in new[] { original, retired })
        {
            var stale = await alpha.SendCommandAsync(Wire(replacement), "get_messages",
                JsonSerializer.Serialize(new { generation }), token);
            Assert.False(stale.Success);
        }
        var replay = await alpha.SendCommandAsync(Wire(replacement), "turn",
            JsonSerializer.Serialize(new { generation = replacement }), token);
        Assert.False(replay.Success);
        Assert.Equal(pending, await restart.RecoverAsync(token));
        var messages = await CheckPaneAsync(alpha, replacement, read, expected, token);
        await restart.AcknowledgeAsync(pending, token);
        Assert.Null(await restart.RecoverAsync(token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restart.AcknowledgeAsync(pending, token));
        await CheckPaneAsync(alpha, replacement, read, expected, token);
        await CheckPaneAsync(beta, sibling, siblingRead, ["beta"], token);
        Assert.Equal(2, (await restart.ListAsync(token)).Sessions.Count);
        Assert.Single(Directory.GetFiles(fixture.Profile("alpha").SessionsDir, "*.ft-continuation"));

        // DisposeAsync can return before the exit pump finishes unregistering.
        // Wait for both notifications before deleting the application root.
        await Task.WhenAll(alpha.KillAsync(Wire(replacement), token), beta.KillAsync(Wire(sibling), token));
        Assert.Equal(0, await replacementExit.Code.WaitAsync(token));
        Assert.Equal(0, await siblingExit.Code.WaitAsync(token));
        foreach (var id in new[] { "alpha", "beta" })
            Assert.Equal("[]", File.ReadAllText(RpcChildRegistry.ManagedPath(fixture.Profile(id))));

        if (complete && Environment.GetEnvironmentVariable("FT_TEST_PANE_TRACE") is { Length: > 0 } path)
        {
            var delayedEvent = await exit.Event.WaitAsync(token);
            var trace = new
            {
                delayedEvent, messages, replacement,
                writerExit = new { sessionId = Wire(original), exitCode = writerCode, stderrTail = "" },
                retiredExit = new { sessionId = Wire(retired), exitCode = await failedExit.Code, stderrTail = "" },
            };
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            await JsonSerializer.SerializeAsync(output, trace, cancellationToken: token);
        }

        async Task<JsonElement> CheckPaneAsync(RpcPaneService pane, Guid generation,
            Func<CancellationToken, Task> check, string[] expected, CancellationToken token)
        {
            await check(token);
            var result = await pane.SendCommandAsync(Wire(generation), "get_messages", JsonSerializer.Serialize(new { generation }), token);
            await check(token);
            Assert.True(result.Success);
            using var doc = JsonDocument.Parse(result.DataJson!);
            Assert.Equal(generation, doc.RootElement.GetProperty("generation").GetGuid());
            var restored = doc.RootElement.GetProperty("messages");
            Assert.Equal(expected, restored.EnumerateArray().Select((message, index) =>
            {
                var content = message.GetProperty("content");
                Assert.Equal(index == 2 ? "assistant" : "user", message.GetProperty("role").GetString());
                return index == 2 ? Assert.Single(content.EnumerateArray()).GetProperty("text").GetString() : content.GetString();
            }));
            return restored.Clone();
        }

        async Task<Func<CancellationToken, Task>> BindPaneAsync(RpcPaneService pane, Guid generation,
            ManagedSessionHistory history, CancellationToken token)
        {
            var preflight = await TransferPaneAsync(pane, generation, history, null, token);
            return await preflight.BindReaderAsync(token);
        }

        async Task<HistoryPreflight> TransferPaneAsync(RpcPaneService pane, Guid generation,
            ManagedSessionHistory history, ContinuationIntent? intent, CancellationToken token)
        {
            using var reply = new MemoryStream();
            using var request = new PanePipe(pane, Wire(generation), generation, history.SessionId, intent, reply);
            return await history.TransferAsync(request, reply, token, intent);
        }
    }

    // Only the tiny synthetic frames travel in test RPC. No path or resume override.
    private sealed class PanePipe(RpcPaneService pane, string wire, Guid generation, string sessionId, ContinuationIntent? intent,
        MemoryStream reply) : MemoryStream
    {
        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            var command = JsonSerializer.Serialize(new { generation, sessionId, complete = intent?.Assistant is not null, frame = ToArray() });
            var result = await pane.SendCommandAsync(wire, intent is not null ? "turn" : "bind", command, cancellationToken);
            Assert.True(result.Success, result.Error);
            reply.Write(Encoding.UTF8.GetBytes(result.DataJson!));
            reply.Position = 0;
        }
    }

    private sealed class PaneExit(string wire) : IRpcPaneSink
    {
        private readonly TaskCompletionSource<int> _code = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> Code => _code.Task;
        private readonly TaskCompletionSource<JsonElement> _event = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<JsonElement> Event => _event.Task;
        public Task PublishEventAsync(string sessionId, string? eventType, string json, bool truncated)
        {
            if (sessionId == wire && eventType == "message_start")
                _event.TrySetResult(JsonSerializer.SerializeToElement(new
                {
                    sessionId, eventType, @event = JsonSerializer.Deserialize<JsonElement>(json), truncated,
                }));
            return Task.CompletedTask;
        }
        public Task PublishExitAsync(string sessionId, int exitCode, string stderrTail)
        {
            if (sessionId == wire) _code.TrySetResult(exitCode);
            return Task.CompletedTask;
        }
    }

    private static string InstallPaneFixture(ManagedLaunchFixture fixture, string source,
        string name = "pane.mjs", string bootstrap = "")
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var nodeDir = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .First(dir => Path.IsPathFullyQualified(dir) && File.Exists(Path.Combine(dir, "node")));
        var path = Path.Combine(fixture.ArtifactRoot, name);
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, name));
        File.WriteAllText(path, "#!/usr/bin/env node\nconst source = " +
            JsonSerializer.Serialize(Path.GetFullPath(source)) + ";\n" + bootstrap + script);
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
