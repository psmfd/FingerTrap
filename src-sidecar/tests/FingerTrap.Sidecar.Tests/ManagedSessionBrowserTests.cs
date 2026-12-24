using System.Diagnostics;
using System.Security.Cryptography;
using FingerTrap.Sidecar.Abstractions;
using FingerTrap.Sidecar.Ipc;
using FingerTrap.Sidecar.Runtime;
using FingerTrap.Sidecar.Sessions;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed partial class ManagedSessionBrowserTests : IDisposable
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
        var profile = Profile(id, runtime);
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(profile.SessionsDir, "shared")).FullName,
            "history.jsonl");
        File.WriteAllText(path, JsonConvert.SerializeObject(new
        {
            type = "session", version = 3, id = "s-42", cwd = _app,
        }));
        return (new ManagedSessionBrowser(new ProfileDiscovery(profile, _app)), path);
    }

    private RuntimeProfile Profile(string id, string runtime = "pi-1") =>
        RuntimeProfile.Parse(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            version = 1, id, runtimeId = runtime, credentialRefs = Array.Empty<object>(),
        }), _app);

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
        await Assert.ThrowsAsync<InvalidOperationException>(() => beta.TakeHistoryAsync(reference, Token));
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
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.TakeHistoryAsync(reference, Token));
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

    [Fact]
    public async Task HistoryTransfer_ChildReceivesVerifiedBytesAfterSourceReplacement()
    {
        var (browser, file) = Create("alpha");
        File.AppendAllText(file, "\r\n{\"type\":\"session_info\",\"name\":\"café\"}\n");
        var expected = File.ReadAllBytes(file);
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        var history = await browser.TakeHistoryAsync(reference, Token);
        Assert.Equal(("alpha", "pi-1", _app, "s-42"),
            (history.ProfileId, history.RuntimeId, history.Workspace, history.SessionId));
        Assert.Equal(expected.Length, history.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)), history.Digest);

        File.Move(file, file + ".old");
        File.WriteAllText(file, "replacement");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            ArgumentList = { FakePiShim.FakePiDllPath(), "--history-digest" },
        };
        using var child = Process.Start(start)!;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await history.CopyToAsync(child.StandardInput.BaseStream, budget.Token);
            child.StandardInput.Close();
            await child.WaitForExitAsync(budget.Token);
            Assert.Equal(0, child.ExitCode);
            Assert.Equal(history.Digest, await child.StandardOutput.ReadLineAsync(budget.Token));
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
        Assert.Equal("replacement", File.ReadAllText(file));
    }

    [Fact]
    public async Task HistoryTransfer_OnlyOneClaimAndNoRetryAfterPartialWrite()
    {
        var (browser, _) = Create("alpha");
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        var claims = new[] { browser.TakeHistoryAsync(reference, Token), browser.TakeHistoryAsync(reference, Token) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.WhenAll(claims));
        var history = await Assert.Single(claims, task => task.IsCompletedSuccessfully);
        using var broken = new InterruptedStream();
        await Assert.ThrowsAsync<IOException>(() => history.CopyToAsync(broken, Token).AsTask());
        Assert.InRange(broken.Length, 1, history.Length - 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => history.CopyToAsync(Stream.Null, Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.TakeHistoryAsync(reference, Token));
        var fresh = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        await (await browser.TakeHistoryAsync(fresh, Token)).CopyToAsync(Stream.Null, Token);
    }

    [Fact]
    public async Task HistoryTransfer_CancelBeforeClaimPreservesReferenceButCancelledWriteConsumesIt()
    {
        var (browser, _) = Create("alpha");
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            browser.TakeHistoryAsync(reference, cancelled.Token));
        var history = await browser.TakeHistoryAsync(reference, Token);
        using var destination = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            history.CopyToAsync(destination, cancelled.Token).AsTask());
        Assert.Equal(0, destination.Length);
        await Assert.ThrowsAsync<InvalidOperationException>(() => history.CopyToAsync(destination, Token).AsTask());
    }

    [Fact]
    public async Task HistoryTransfer_DoesNotReplaceInvalidUtf8WithDisplayText()
    {
        var (browser, file) = Create("alpha");
        File.AppendAllText(file, "\n{\"type\":\"message\",\"text\":\"");
        using (var stream = File.Open(file, FileMode.Append)) stream.WriteByte(0xff);
        File.AppendAllText(file, "\"}\n");
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.TakeHistoryAsync(reference, Token));
    }

    [Theory]
    [InlineData("alpha")]
    [InlineData("beta")]
    public async Task Handoff_RestoresInPiReceiver(string profileId)
    {
        var source = Environment.GetEnvironmentVariable("FT_TEST_PI_HISTORY_RECEIVER");
        Assert.SkipWhen(string.IsNullOrEmpty(source), "Opt in with the Pi #86 receiver and Node 24.");
        var (browser, file) = Create(profileId);
        const string timestamp = "2026-01-01T00:00:00Z";
        var header = new { type = "session", version = 3, id = "s-42", cwd = _app, timestamp };
        var entry = new
        {
            type = "message", id = "one", parentId = (string?)null, timestamp,
            message = new { role = "user", content = profileId + " café", timestamp = 1 },
        };
        File.WriteAllLines(file, [JsonConvert.SerializeObject(header), JsonConvert.SerializeObject(entry)]);
        var original = File.ReadAllBytes(file);
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        var history = await browser.TakeHistoryAsync(reference, Token);
        var intent = new ContinuationIntent(Guid.NewGuid(), "next");
        var proposal = await ReceiveAsync(history, source!, profileId, "s-42", intent);
        var saved = await proposal.SaveContinuationAsync(Token);
        Assert.Equal(intent.SessionId.ToString("D"), saved);
        var restarted = new ManagedSessionBrowser(new ProfileDiscovery(Profile(profileId), _app));
        var recovery = Assert.IsType<ContinuationRecovery>(await restarted.RecoverAsync(Token));
        Assert.True(recovery.Published);
        Assert.Equal(intent.SessionId, recovery.Record.SessionId);
        var rows = (await restarted.ListAsync(Token)).Sessions;
        Assert.Equal(2, rows.Count);
        var branch = rows.Single(row => row.Id == saved);
        // A valid receipt and readable context are insufficient if AgentSession startup fails.
        var savedPath = Directory.GetFiles(Profile(profileId).SessionsDir, "*.ft-continuation").Single();
        var savedBytes = File.ReadAllBytes(savedPath);
        var rejected = await restarted.TakeHistoryAsync(branch.SessionRef!, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReceiveAsync(rejected, source!, profileId, saved, null, applicationRoot: "relative"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rejected.CopyToAsync(Stream.Null, Token).AsTask());
        var retry = new ManagedSessionBrowser(new ProfileDiscovery(Profile(profileId), _app));
        Assert.Equal(recovery, await retry.RecoverAsync(Token));
        var fresh = (await retry.ListAsync(Token)).Sessions.Single(row => row.Id == saved);
        var restored = await retry.TakeHistoryAsync(fresh.SessionRef!, Token);
        var acknowledgement = await ReceiveAsync(restored, source!, profileId, saved, null);
        await acknowledgement.CheckProposalAsync(Token);
        await retry.AcknowledgeAsync(recovery, Token);
        Assert.Null(await retry.RecoverAsync(Token));
        Assert.Equal(savedBytes, File.ReadAllBytes(savedPath));
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    private async Task<HistoryPreflight> ReceiveAsync(ManagedSessionHistory history, string source,
        string profileId, string sessionId, ContinuationIntent? intent, string? applicationRoot = null,
        bool complete = false)
    {
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = _app,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "history-receiver.mjs"),
                Path.GetFullPath(source), profileId, sessionId },
        };
        start.Environment.Clear();
        var home = Directory.CreateDirectory(Path.Combine(_app, "isolated-home")).FullName;
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        if (complete) start.Environment["FT_TEST_COMPLETE_TURN"] = "1";
        start.Environment["FT_TEST_APPLICATION_ROOT"] = applicationRoot ?? _app;
        start.Environment["FT_TEST_WORKSPACE"] = _app;
        using var child = Process.Start(start)!;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var preflight = await history.TransferAsync(child.StandardInput.BaseStream,
                child.StandardOutput.BaseStream, budget.Token, intent);
            await child.WaitForExitAsync(budget.Token);
            Assert.Equal(0, child.ExitCode);
            return preflight;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(home));
        }
    }

    [Fact]
    public async Task Handoff_PreviousReceiptCannotAcknowledgeAnIdenticalSnapshot()
    {
        var (browser, _) = Create("alpha");
        async Task<ManagedSessionHistory> ClaimAsync()
        {
            var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
            return await browser.TakeHistoryAsync(reference, Token);
        }
        using var reply = new MemoryStream();
        using var request = new ReceiptPipe(reply, header => header);
        await (await ClaimAsync()).TransferAsync(request, reply, Token);
        reply.Position = 0;
        var next = await ClaimAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.TransferAsync(Stream.Null, reply, Token));
        var cancelled = await ClaimAsync();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelled.TransferAsync(Stream.Null, reply, stop.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cancelled.TransferAsync(request, reply, Token));
    }

    private sealed class ReceiptPipe(MemoryStream reply, Func<string, string> respond) : MemoryStream
    {
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            var data = ToArray();
            var header = System.Text.Encoding.UTF8.GetString(data, 0, Array.IndexOf(data, (byte)'\n'));
            reply.Write(System.Text.Encoding.UTF8.GetBytes(respond(header)));
            reply.Position = 0;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("nonce")]
    [InlineData("digest")]
    [InlineData("duplicate")]
    [InlineData("partial")]
    [InlineData("oversize")]
    [InlineData("extra")]
    public async Task Handoff_RequiresCompleteMatchingReceipt(string fault)
    {
        var (browser, _) = Create("alpha");
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        var history = await browser.TakeHistoryAsync(reference, Token);
        using var reply = new MemoryStream();
        using var request = new ReceiptPipe(reply, header => fault switch
        {
            "scope" => header.Replace("alpha", "other", StringComparison.Ordinal),
            "nonce" => header.Replace("\"nonce\":\"", "\"nonce\":\"0", StringComparison.Ordinal),
            "digest" => header.Replace(history.Digest, "wrong", StringComparison.Ordinal),
            "duplicate" => "{\"nonce\":null," + header[1..],
            "partial" => header[..^1],
            "oversize" => header + new string(' ', 65536),
            "extra" => header + "{}",
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => history.TransferAsync(request, reply, Token));
        Assert.DoesNotContain(_app, error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => history.TransferAsync(request, reply, Token));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("edit")]
    [InlineData("replace")]
    [InlineData("refresh")]
    [InlineData("unchanged")]
    public async Task Handoff_RechecksBaseAtReceiptAndBeforeProposal(string change)
    {
        var (browser, file) = Create("alpha");
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        var history = await browser.TakeHistoryAsync(reference, Token);
        using var reply = new MemoryStream();
        using var request = new ReceiptPipe(reply, header => header);
        if (change == "before")
        {
            File.AppendAllText(file, "\n");
            await Assert.ThrowsAsync<InvalidOperationException>(() => history.TransferAsync(request, reply, Token));
            return;
        }
        var preflight = await history.TransferAsync(request, reply, Token);
        if (change == "edit") File.AppendAllText(file, "\n");
        if (change == "replace")
        {
            File.Copy(file, file + ".new");
            File.Move(file + ".new", file, overwrite: true);
        }
        if (change == "refresh") await browser.ListAsync(Token);
        var expected = File.ReadAllBytes(file);
        if (change == "unchanged") await preflight.CheckProposalAsync(Token);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => preflight.CheckProposalAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => preflight.CheckProposalAsync(Token));
        Assert.Equal(expected, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("prompt")]
    [InlineData("parent")]
    [InlineData("duplicate")]
    [InlineData("role")]
    [InlineData("refresh")]
    [InlineData("stale")]
    [InlineData("late")]
    [InlineData("tamper")]
    [InlineData("full")]
    [InlineData("continuations-full")]
    [InlineData("cancel")]
    [InlineData("save")]
    public async Task Continuation_PublishesOnlyTheBoundUserMessageOnce(string scenario)
    {
        var (_, file) = Create("alpha");
        var profile = Profile("alpha");
        var (other, _) = Create("beta");
        File.AppendAllText(file, "\n" + JsonConvert.SerializeObject(new
        {
            type = "message", id = "one", parentId = (string?)null, timestamp = "2026-01-01T00:00:00Z",
            message = new { role = "user", content = "first", timestamp = 1 },
        }));
        var original = File.ReadAllBytes(file);
        var browser = new ManagedSessionBrowser(new ProfileDiscovery(profile, _app, path =>
        {
            if (scenario == "late" && path == file && Directory.EnumerateFiles(profile.SessionsDir, "*.tmp").Any())
                File.AppendAllText(file, "\n");
            if (scenario == "tamper" && path == file)
            {
                foreach (var staging in Directory.EnumerateFiles(profile.SessionsDir, "*.tmp"))
                    File.WriteAllBytes(staging, new byte[File.ReadAllBytes(staging).Length]);
            }
        }));
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        var history = await browser.TakeHistoryAsync(reference, Token);
        var proposal = new
        {
            type = "message", id = scenario == "duplicate" ? "one" : "two",
            parentId = scenario == "parent" ? "other" : "one", timestamp = "2026-01-01T00:00:01Z",
            message = new { role = scenario == "role" ? "assistant" : "user", content = "next", timestamp = 2 },
        };
        using var reply = new MemoryStream();
        using var request = new ReceiptPipe(reply, header =>
            header[..^1] + ",\"proposal\":" + JsonConvert.SerializeObject(proposal) + "}");
        var transfer = history.TransferAsync(request, reply, Token,
            new ContinuationIntent(Guid.NewGuid(), scenario == "prompt" ? "other" : "next"));
        if (scenario is "prompt" or "parent" or "duplicate" or "role")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => transfer);
        }
        else
        {
            var pending = await transfer;
            if (scenario == "refresh") await browser.ListAsync(Token);
            if (scenario == "stale") File.AppendAllText(file, "\n");
            if (scenario == "continuations-full")
            {
                using var filler = File.Create(Path.Combine(profile.SessionsDir, $"{Guid.NewGuid():D}.ft-continuation"));
                filler.Write("{}\n"u8);
                filler.SetLength(ProfileFiles.SessionLimit);
            }
            if (scenario == "full")
            {
                for (var i = 1; i < SessionStore.DefaultDeepParseCap; i++)
                    File.WriteAllText(Path.Combine(profile.SessionsDir, "shared", $"{i}.jsonl"), "{}");
            }
            if (scenario == "save")
            {
                var id = await pending.SaveContinuationAsync(Token);
                var rows = (await browser.ListAsync(Token)).Sessions;
                Assert.Equal(2, rows.Count);
                var branch = rows.Single(row => row.Id == id);
                var saved = await browser.TakeHistoryAsync(branch.SessionRef!, Token);
                using var contents = new MemoryStream();
                await saved.CopyToAsync(contents, Token);
                var lines = System.Text.Encoding.UTF8.GetString(contents.ToArray()).Split('\n');
                Assert.Equal(4, lines.Length);
                Assert.Equal(File.ReadAllLines(file)[1], lines[1]);
                Assert.Equal(JsonConvert.SerializeObject(proposal), lines[2]);
            }
            else if (scenario == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    pending.SaveContinuationAsync(new CancellationToken(canceled: true)));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => pending.SaveContinuationAsync(Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending.SaveContinuationAsync(Token));
        }
        Assert.Empty(Directory.EnumerateFiles(profile.SessionsDir, "*.tmp"));
        Assert.Equal(scenario is "save" or "continuations-full" ? 1 : 0,
            Directory.GetFiles(profile.SessionsDir, "*.ft-continuation").Length);
        if (scenario == "continuations-full") Assert.Single((await browser.ListAsync(Token)).Sessions);
        Assert.Single((await other.ListAsync(Token)).Sessions);
        if (scenario is "stale" or "late") original = [.. original, (byte)'\n'];
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Continuation_LeavesProfileReadableAtCapacity(bool fullRoot)
    {
        var (_, file) = Create("alpha");
        var profile = Profile("alpha");
        File.AppendAllText(file, "\n{\"type\":\"message\",\"id\":\"one\",\"parentId\":null}");
        var root = profile.SessionsDir;
        string? prior = null;
        var appended = false;
        var exceeded = false;
        var browser = new ManagedSessionBrowser(new ProfileDiscovery(profile, _app, path =>
        {
            if (!Directory.EnumerateFiles(root, "*.tmp").Any()) return;
            if (fullRoot)
            {
                exceeded |= Directory.EnumerateFileSystemEntries(root).Count() > SessionStore.DefaultDeepParseCap;
                return;
            }
            if (path == file || appended) return;
            if (prior is null) prior = path;
            else
            {
                // The previous sibling was read already. The append fits without the branch.
                File.AppendAllText(prior, new string(' ', 1024));
                appended = true;
            }
        }));
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        var history = await browser.TakeHistoryAsync(reference, Token);
        using var reply = new MemoryStream();
        using var request = new ReceiptPipe(reply, header => header[..^1] +
            ""","proposal":{"type":"message","id":"two","parentId":"one","timestamp":"2026-01-01T00:00:01Z","message":{"role":"user","content":"next","timestamp":2}}}""");
        var pending = await history.TransferAsync(request, reply, Token, new ContinuationIntent(Guid.NewGuid(), "next"));
        var count = fullRoot ? SessionStore.DefaultDeepParseCap - 1 : 9;
        var remaining = 64L * 1024 * 1024 - new FileInfo(file).Length - 1024;
        for (var i = 0; i < count; i++)
        {
            using var sibling = File.Create(Path.Combine(root, $"sibling-{i}.jsonl"));
            sibling.Write("{}\n"u8);
            if (fullRoot) continue;
            var length = remaining / (count - i);
            sibling.SetLength(length);
            remaining -= length;
        }
        string? saved = null;
        var failure = await Record.ExceptionAsync(async () => { saved = await pending.SaveContinuationAsync(Token); });
        Assert.False(exceeded);
        Assert.Equal(!fullRoot, appended);
        var restarted = new ManagedSessionBrowser(new ProfileDiscovery(profile, _app));
        var rows = (await restarted.ListAsync(Token)).Sessions;
        if (fullRoot)
        {
            Assert.Single(rows);
            Assert.IsType<InvalidOperationException>(failure);
        }
        else
        {
            Assert.Null(failure);
            Assert.Equal(2, rows.Count);
            await restarted.TakeHistoryAsync(rows.Single(row => row.Id == saved).SessionRef!, Token);
        }
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp"));
        Assert.Equal(count, Directory.GetFiles(root, "*.jsonl").Length);
    }

    [Fact]
    public async Task Continuation_NewProcessDiscoversSaveWithoutRetainedId()
    {
        const string variable = "FT_TEST_CONTINUATION_ROOT";
        if (Environment.GetEnvironmentVariable(variable) is { } root)
        {
            var profile = RuntimeProfile.Parse(System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                version = 1, id = "alpha", runtimeId = "pi-1", credentialRefs = Array.Empty<object>(),
            }), root);
            var browser = new ManagedSessionBrowser(new ProfileDiscovery(profile, root));
            var receipt = Assert.IsType<ContinuationRecovery>(await browser.RecoverAsync(Token));
            Assert.True(receipt.Published);
            var rows = (await browser.ListAsync(Token)).Sessions;
            var saved = rows.Single(row => row.Id == receipt.Record.SessionId.ToString("D"));
            var history = await browser.TakeHistoryAsync(saved.SessionRef!, Token);
            Assert.Equal(receipt.Record.Digest, history.Digest);
            return;
        }

        var (_, file) = Create("alpha");
        File.AppendAllText(file, "\n{\"type\":\"message\",\"id\":\"one\",\"parentId\":null}");
        await SaveFixtureAsync(Profile("alpha"));
        var start = TestProcess(nameof(Continuation_NewProcessDiscoversSaveWithoutRetainedId));
        start.Environment[variable] = _app;
        using var child = Process.Start(start)!;
        try
        {
            await child.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    private static ProcessStartInfo TestProcess(string method)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
            start.ArgumentList.Add(typeof(ManagedSessionBrowserTests).Assembly.Location);
        start.ArgumentList.Add("--filter-method");
        start.ArgumentList.Add("*" + method);
        return start;
    }

    [Fact]
    public async Task Continuation_ProcessDeathReleasesLeaseAndPreservesCommittedHistory()
    {
        const string phase = "FT_TEST_CRASH_PHASE";
        const string workspace = "FT_TEST_CRASH_FIXTURE";
        if (Environment.GetEnvironmentVariable(phase) is { } point)
        {
            Assert.True(point is "stage" or "recover");
            var root = Environment.GetEnvironmentVariable(workspace)!;
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), root);
            var profile = RuntimeProfile.Parse(System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                version = 1, id = "alpha", runtimeId = "pi-1", credentialRefs = Array.Empty<object>(),
            }), root);
            // Pause inside the real scan while this process holds the journal lease.
            void Pause(string path)
            {
                if (point == "stage" && !Directory.EnumerateFiles(profile.SessionsDir, "*.tmp").Any()) return;
                if (point == "recover" && !path.EndsWith(".ft-continuation", StringComparison.Ordinal)) return;
                Directory.CreateDirectory(Path.Combine(root, point));
                using var hold = new ManualResetEventSlim();
                hold.Wait(TimeSpan.FromSeconds(60), Token);
                throw new TimeoutException("Parent did not terminate the paused writer.");
            }

            await SaveFixtureAsync(profile, root, point == "stage" ? Pause : null, complete: true);
            var reader = new ManagedSessionBrowser(new ProfileDiscovery(profile, root, Pause));
            await reader.RecoverAsync(Token);
            Assert.Fail("Crash checkpoint was missed.");
            return;
        }

        var (_, file) = Create("alpha");
        var (beta, sibling) = Create("beta");
        const string message = """
            {"type":"message","id":"one","parentId":null,"timestamp":"2026-01-01T00:00:00Z","message":{"role":"user","content":"alpha café","timestamp":1}}
            """;
        File.AppendAllText(file, "\n" + message);
        File.AppendAllText(sibling, "\n" + message.Replace("alpha", "beta", StringComparison.Ordinal));
        var original = File.ReadAllBytes(file);
        var alpha = Profile("alpha");
        var restart = new ManagedSessionBrowser(new ProfileDiscovery(alpha, _app));

        async Task InterruptAsync(string checkpoint)
        {
            var start = TestProcess(nameof(Continuation_ProcessDeathReleasesLeaseAndPreservesCommittedHistory));
            start.Environment[workspace] = _app;
            start.Environment[phase] = checkpoint;
            // Keep the killed test runner's own temporary directory under parent cleanup.
            foreach (var key in new[] { "TMPDIR", "TMP", "TEMP" }) start.Environment[key] = _app;
            using var child = Process.Start(start)!;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
            budget.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                while (!Directory.Exists(Path.Combine(_app, checkpoint)))
                {
                    Assert.False(child.HasExited, "Writer exited before the crash checkpoint.");
                    await Task.Delay(25, budget.Token);
                }
                await Assert.ThrowsAsync<InvalidOperationException>(() => restart.RecoverAsync(budget.Token));
                await SaveFixtureAsync(Profile("beta"));
                var independent = Assert.IsType<ContinuationRecovery>(await beta.RecoverAsync(budget.Token));
                Assert.True(independent.Published);
                await beta.AcknowledgeAsync(independent, budget.Token);
                Assert.False(child.HasExited);
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            Assert.NotEqual(0, child.ExitCode);
        }

        await InterruptAsync("stage");
        Assert.Single(Directory.GetFiles(alpha.SessionsDir, "*.tmp"));
        Assert.Null(await restart.RecoverAsync(Token));
        Assert.Equal("s-42", Assert.Single((await restart.ListAsync(Token)).Sessions).Id);

        await InterruptAsync("recover");
        var recovered = Assert.IsType<ContinuationRecovery>(await restart.RecoverAsync(Token));
        Assert.True(recovered.Published);
        var rows = (await restart.ListAsync(Token)).Sessions;
        Assert.Equal(2, rows.Count);
        var id = recovered.Record.SessionId.ToString("D");
        var branch = rows.Single(row => row.Id == id);
        var history = await restart.TakeHistoryAsync(branch.SessionRef!, Token);
        Assert.Equal(recovered.Record.Digest, history.Digest);
        var published = Assert.Single(Directory.GetFiles(alpha.SessionsDir, "*.ft-continuation"));
        var lines = File.ReadAllLines(published);
        Assert.Equal(4, lines.Length);
        var pair = TurnProposal();
        for (var index = 0; index < pair.Count; index++)
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(pair[index],
                System.Text.Json.Nodes.JsonNode.Parse(lines[index + 2])));
        if (Environment.GetEnvironmentVariable("FT_TEST_PI_HISTORY_RECEIVER") is { Length: > 0 } source)
        {
            var restored = await ReceiveAsync(history, source, "alpha", id, null, complete: true);
            await restored.CheckProposalAsync(Token);
        }
        await restart.AcknowledgeAsync(recovered, Token);
        Assert.Null(await restart.RecoverAsync(Token));
        Assert.Equal(original, File.ReadAllBytes(file));
        Assert.Equal(3, (await beta.ListAsync(Token)).Sessions.Count);
    }

    [Fact]
    public async Task Continuation_RetiredWorkspaceCanAcknowledgeButCannotResume()
    {
        var (_, activeFile) = Create("alpha");
        var profile = Profile("alpha");
        var retired = Directory.CreateDirectory(Path.Combine(_app, "retired")).FullName;
        const string entry = """{"type":"message","id":"one","parentId":null}""";
        File.AppendAllText(activeFile, "\n" + entry);
        var header = new { type = "session", version = 3, id = "s-42", cwd = retired };
        File.WriteAllLines(activeFile + ".retired.jsonl", [JsonConvert.SerializeObject(header), entry]);
        await SaveFixtureAsync(profile, retired);
        var saved = Directory.GetFiles(profile.SessionsDir, "*.ft-continuation").Single();
        var contents = File.ReadAllBytes(saved);
        Directory.Delete(retired);

        var active = new ManagedSessionBrowser(new ProfileDiscovery(profile, _app));
        await Assert.ThrowsAsync<InvalidOperationException>(() => active.RecoverAsync(Token));
        var restarted = new ManagedSessionBrowser(new ProfileDiscovery(profile, retired));
        var receipt = Assert.IsType<ContinuationRecovery>(await restarted.RecoverAsync(Token));
        Assert.True(receipt.Published);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(contents)), receipt.Record.Digest);
        var rows = (await restarted.ListAsync(Token)).Sessions;
        var branch = rows.Single(row => row.Id == receipt.Record.SessionId.ToString("D"));
        Assert.True(branch.CwdMissing);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ValidateAsync(branch.SessionRef!, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.TakeHistoryAsync(branch.SessionRef!, Token));
        await restarted.AcknowledgeAsync(receipt, Token);

        Assert.Null(await active.RecoverAsync(Token));
        await SaveFixtureAsync(profile);
        Assert.True(Assert.IsType<ContinuationRecovery>(await active.RecoverAsync(Token)).Published);
        Assert.False(Directory.Exists(retired));
        Assert.Equal(contents, File.ReadAllBytes(saved));
    }

    [Fact]
    public async Task Continuation_HostRequiresTheSameObservedPublicationAcrossRestarts()
    {
        var (_, file) = Create("alpha");
        var profile = Profile("alpha");
        var retired = Directory.CreateDirectory(Path.Combine(_app, "retired workspace")).FullName;
        var header = new { type = "session", version = 3, id = "s-42", cwd = retired };
        File.WriteAllLines(file, [JsonConvert.SerializeObject(header),
            """{"type":"message","id":"one","parentId":null}"""]);
        await SaveFixtureAsync(profile, retired);
        Directory.Delete(retired);
        var saved = Directory.GetFiles(profile.SessionsDir, "*.ft-continuation").Single();
        var bytes = File.ReadAllBytes(saved);
        var fixture = Path.Combine(_app, "settings.json");
        File.WriteAllText(fixture, """{"version":2,"pi":{"mode":"managed","profileId":"alpha","runtimeId":"pi-1"}}""");

        async Task<string?> RunAsync(string workspace, string expected, params string[] extra)
        {
            const string host = "FingerTrap.Sidecar.Qualification";
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../",
                host, "bin", configuration, "net10.0", host + ".dll"));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { dll, "--continuation-recovery", _app, fixture, workspace },
            };
            foreach (var arg in extra) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var stdout = child.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = child.StandardError.ReadToEndAsync(timeout.Token);
            try { await child.WaitForExitAsync(timeout.Token); }
            finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            if (expected == "failure")
            {
                Assert.Equal(1, child.ExitCode);
                Assert.Empty(await stdout);
                Assert.Equal("Continuation recovery failed.", (await stderr).Trim());
                return null;
            }

            Assert.Empty(await stderr);
            Assert.Equal(0, child.ExitCode);
            var output = await stdout;
            Assert.DoesNotContain(_app, output, StringComparison.Ordinal);
            using var document = System.Text.Json.JsonDocument.Parse(output);
            var result = document.RootElement;
            Assert.Equal(expected, result.GetProperty("status").GetString());
            if (expected == "acknowledged") return null;
            var receipt = result.GetProperty("receipt").GetString();
            if (expected == "none") Assert.Null(receipt);
            else
            {
                Assert.Equal(64, receipt!.Length);
                Assert.Contains(result.GetProperty("sessionId").GetGuid().ToString("D"), saved, StringComparison.Ordinal);
            }
            return receipt;
        }

        await RunAsync(_app, "failure");
        var published = await RunAsync(retired, "published");
        File.Delete(saved);
        await RunAsync(retired, "failure", "--ack", published!);
        var absent = await RunAsync(retired, "unconfirmed");
        Assert.NotEqual(published, absent);
        File.WriteAllBytes(saved, bytes);
        await RunAsync(retired, "failure", "--ack", absent!);
        await RunAsync(retired, "acknowledged", "--ack", published!);
        await RunAsync(retired, "failure", "--ack", published!);
        await RunAsync(retired, "none");
        Assert.False(Directory.Exists(retired));
        Assert.Equal(bytes, File.ReadAllBytes(saved));
    }

    private async Task SaveFixtureAsync(RuntimeProfile profile, string? workspace = null, Action<string>? opening = null,
        bool complete = false)
    {
        var intent = new ContinuationIntent(Guid.NewGuid(), "next", complete ? new AssistantTarget("faux", "faux-1") : null);
        var browser = new ManagedSessionBrowser(new ProfileDiscovery(profile, workspace ?? _app, opening));
        var original = (await browser.ListAsync(Token)).Sessions.Single(row => row.Id == "s-42");
        var history = await browser.TakeHistoryAsync(original.SessionRef!, Token);
        using var reply = new MemoryStream();
        var pair = TurnProposal();
        var proposal = complete ? pair : pair[0]!;
        using var request = new ReceiptPipe(reply, header =>
            header[..^1] + ",\"proposal\":" + proposal.ToJsonString() + "}");
        var pending = await history.TransferAsync(request, reply, Token, intent);
        _ = await pending.SaveContinuationAsync(Token);
    }

    [Theory]
    [InlineData("recover")]
    [InlineData("edited")]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("scope")]
    [InlineData("stale")]
    [InlineData("lock")]
    [InlineData("oversized")]
    [InlineData("unconfirmed")]
    public async Task Continuation_ReconcilesLostAcknowledgementBeforeAnotherSave(string scenario)
    {
        var (_, file) = Create("alpha");
        File.AppendAllText(file, "\n{\"type\":\"message\",\"id\":\"one\",\"parentId\":null}");
        var profile = Profile("alpha");
        var intentFile = Path.Combine(profile.Root, ".pending-continuation.json");
        Task SaveAsync() => SaveFixtureAsync(profile);
        await SaveAsync();
        Assert.True(File.Exists(intentFile));
        var marker = File.ReadAllText(intentFile);
        Assert.DoesNotContain("next", marker, StringComparison.Ordinal);
        Assert.DoesNotContain(_app, marker, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(SaveAsync);
        Assert.Equal(marker, File.ReadAllText(intentFile));
        var restarted = new ManagedSessionBrowser(new ProfileDiscovery(profile, _app));
        var receipt = Assert.IsType<ContinuationRecovery>(await restarted.RecoverAsync(Token));
        Assert.True(receipt.Published);
        var rows = (await restarted.ListAsync(Token)).Sessions;
        Assert.Equal(2, rows.Count);
        var savedId = receipt.Record.SessionId.ToString("D");
        await restarted.TakeHistoryAsync(rows.Single(row => row.Id == savedId).SessionRef!, Token);
        var destination = Path.Combine(profile.SessionsDir, savedId + ".ft-continuation");
        switch (scenario)
        {
            case "lock":
                using (new FileStream(intentFile + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RecoverAsync(Token));
                    await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.AcknowledgeAsync(receipt, Token));
                }
                Assert.Equal(receipt, await restarted.RecoverAsync(Token));
                return;
            case "oversized":
                File.AppendAllText(intentFile, new string(' ', 1024));
                await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RecoverAsync(Token));
                break;
            case "unconfirmed":
                File.Move(destination, destination + ".old");
                var unresolved = Assert.IsType<ContinuationRecovery>(await restarted.RecoverAsync(Token));
                Assert.False(unresolved.Published);
                await restarted.AcknowledgeAsync(unresolved, Token);
                Assert.Null(await restarted.RecoverAsync(Token));
                Assert.True(File.Exists(destination + ".old"));
                return;
            case "edited":
                File.AppendAllText(destination, "\n");
                await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RecoverAsync(Token));
                break;
            case "missing":
                File.Move(destination, destination + ".old");
                var absent = Assert.IsType<ContinuationRecovery>(await restarted.RecoverAsync(Token));
                Assert.False(absent.Published);
                await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.AcknowledgeAsync(receipt, Token));
                File.Move(destination + ".old", destination);
                await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.AcknowledgeAsync(absent, Token));
                return;
            case "corrupt":
                File.WriteAllText(intentFile, "{");
                await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RecoverAsync(Token));
                break;
            case "scope":
                var wrong = new ManagedSessionBrowser(new ProfileDiscovery(Profile("alpha", "pi-2"), _app));
                await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.RecoverAsync(Token));
                var other = new ManagedSessionBrowser(new ProfileDiscovery(profile, Path.Combine(_app, "elsewhere")));
                await Assert.ThrowsAsync<InvalidOperationException>(() => other.RecoverAsync(Token));
                Assert.Equal(receipt, await restarted.RecoverAsync(Token));
                return;
            case "stale":
                await restarted.AcknowledgeAsync(receipt, Token);
                await SaveAsync();
                Assert.NotEqual(receipt, await restarted.RecoverAsync(Token));
                break;
            default:
                await restarted.AcknowledgeAsync(receipt, Token);
                Assert.Null(await restarted.RecoverAsync(Token));
                Assert.True(File.Exists(destination));
                Assert.False(File.Exists(intentFile));
                return;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.AcknowledgeAsync(receipt, Token));
        Assert.True(File.Exists(intentFile));
    }

    private sealed class InterruptedStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteByte(buffer.Span[0]);
            throw new IOException("Simulated interruption");
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"type\":\"session\"}")]
    [InlineData("{\"type\":\"session\",\"type\":\"message\"}")]
    [InlineData("null")]
    public async Task HistoryTransfer_RejectsCorruptRowsEvenWhenListed(string row)
    {
        var (browser, file) = Create("alpha");
        File.AppendAllText(file, "\n" + row + "\n");
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.TakeHistoryAsync(reference, Token));
    }

    public void Dispose() => Directory.Delete(_app, recursive: true);
}
