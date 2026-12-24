using System.Diagnostics;
using System.Text.Json;
using FingerTrap.Sidecar.Ipc;
using FingerTrap.Sidecar.PiRpc;
using FingerTrap.Sidecar.Sessions;
using StreamJsonRpc;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed partial class ManagedSessionBrowserTests
{
    [Fact]
    public async Task NativeIpc_AbortPreservesCommittedTurnAcrossHostRestart()
    {
        var source = Environment.GetEnvironmentVariable("FT_TEST_PI_RPC_RECEIVER");
        Assert.SkipWhen(string.IsNullOrEmpty(source) || OperatingSystem.IsWindows(),
            "Requires the Pi #88 receiver and Unix Node 24 launcher.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        var token = budget.Token;
        using var fixture = new ManagedLaunchFixture();
        var profile = fixture.Profile("alpha");
        var directory = Directory.CreateDirectory(Path.Combine(profile.SessionsDir, "shared"));
        var file = Path.Combine(directory.FullName, "original.jsonl");
        var header = new { type = "session", version = 3, id = "s-42", cwd = fixture.Cwd, timestamp = DateTimeOffset.UnixEpoch };
        File.WriteAllLines(file, [JsonSerializer.Serialize(header),
            """{"type":"message","id":"one","parentId":null,"timestamp":"2026-01-01T00:00:00Z","message":{"role":"user","content":"seed","timestamp":1}}"""]);
        await SaveFixtureAsync(profile, fixture.Cwd, complete: true);
        var settings = Path.Combine(fixture.Root, "settings.json");
        File.WriteAllText(settings, JsonSerializer.Serialize(new
        {
            version = 2, pi = new { mode = "managed", profileId = profile.Id, runtimeId = profile.RuntimeId },
        }));
        ManagedSessionBrowser Browser() => new(new ProfileDiscovery(profile, fixture.Cwd));
        var receipt = Assert.IsType<ContinuationRecovery>(await Browser().RecoverAsync(token));
        Assert.True(receipt.Published);
        var sessionId = receipt.Record.SessionId.ToString("D");
        var journal = Path.Combine(profile.Root, ".pending-continuation.json");
        var marker = File.ReadAllBytes(journal);
        var original = File.ReadAllBytes(file);

        string? firstSnapshot = null;
        string? nodeDirectory = null;
        async Task RunHostAsync(bool cancel)
        {
            var browser = Browser();
            Assert.Equal(receipt, await browser.RecoverAsync(token));
            var rows = (await browser.ListAsync(token)).Sessions;
            Assert.Equal(2, rows.Count);
            var row = rows.Single(item => item.Id == sessionId);
            var history = await browser.TakeHistoryAsync(row.SessionRef!, token);
            Assert.Equal(receipt.Record.Digest, history.Digest);
            using var bytes = new MemoryStream();
            await history.CopyToAsync(bytes, token);
            // Only synthetic bytes, selected anew for each host. No resume path
            // or history override crosses the public spawn boundary.
            var snapshot = JsonSerializer.Serialize(new
            {
                sessionId, digest = history.Digest, length = history.Length, payload = bytes.ToArray(),
            });
            firstSnapshot ??= snapshot;
            Assert.Equal(firstSnapshot, snapshot);
            nodeDirectory ??= InstallPaneFixture(fixture, source!, "native.mjs", "const snapshot = " + snapshot + ";\n");
            var tools = nodeDirectory;
            const string host = "FingerTrap.Sidecar.Qualification";
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../",
                host, "bin", configuration, "net10.0", host + ".dll"));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                WorkingDirectory = fixture.Root,
                ArgumentList = { dll, fixture.AppRoot, fixture.ArtifactRoot, fixture.DescriptorPath,
                    fixture.Digest, ManagedLaunchFixture.CandidateRevision, tools, settings, fixture.Cwd },
            };
            start.Environment.Clear();
            start.Environment["HOME"] = fixture.Root;
            start.Environment["XDG_CONFIG_HOME"] = fixture.Root;
            start.Environment["PATH"] = tools + ":/usr/bin:/bin";
            start.Environment["DOTNET_NOLOGO"] = "1";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            using var child = Process.Start(start)!;
            try
            {
                using var rpc = new JsonRpc(child.StandardInput.BaseStream, child.StandardOutput.BaseStream);
                var pane = Guid.NewGuid().ToString("D");
                var sibling = Guid.NewGuid().ToString("D");
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                rpc.AddLocalRpcMethod("rpc/event", (Action<RpcEventNotification>)(notification =>
                {
                    if (notification.SessionId == pane && notification.EventType == "turn_start")
                        started.TrySetResult();
                }));
                rpc.StartListening();
                Task<T> Call<T>(string method, object args) =>
                    rpc.InvokeWithParameterObjectAsync<T>("rpc/" + method, args, token);

                async Task ReadAsync(string id)
                {
                    var result = await Call<RpcCommandResult>("getMessages", new { sessionId = id });
                    Assert.True(result.Success);
                    var messages = result.Data!["messages"]!;
                    Assert.Equal(3, messages.Count());
                    Assert.Equal("seed", (string?)messages[0]!["content"]);
                    Assert.Equal("next", (string?)messages[1]!["content"]);
                    Assert.Equal("assistant", (string?)messages[2]!["role"]);
                    Assert.Equal("answer café", (string?)messages[2]!["content"]![0]!["text"]);
                }

                await Call<RpcSpawnResult>("spawn", new { sessionId = pane, cwd = fixture.Cwd });
                await ReadAsync(pane);
                if (cancel)
                {
                    await Call<RpcSpawnResult>("spawn", new { sessionId = sibling, cwd = fixture.Cwd });
                    var prompt = Call<RpcPromptResult>("prompt", new { sessionId = pane, message = "Offline turn" });
                    await started.Task.WaitAsync(token);
                    Assert.False(prompt.IsCompleted);
                    Assert.True((await Call<RpcCommandResult>("abort", new { sessionId = pane })).Success);
                    var outcome = await prompt;
                    Assert.False(outcome.Success);
                    Assert.Equal("cancelled", outcome.Error);
                    await ReadAsync(sibling);
                }
                await rpc.NotifyAsync("shutdown").WaitAsync(token);
                await child.WaitForExitAsync(token);
                Assert.Equal(0, child.ExitCode);
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            Assert.Equal("[]", File.ReadAllText(RpcChildRegistry.ManagedPath(profile)));
            Assert.Equal(original, File.ReadAllBytes(file));
            Assert.Equal(marker, File.ReadAllBytes(journal));
            Assert.Equal(receipt, await Browser().RecoverAsync(token));
            Assert.Single(Directory.GetFiles(profile.SessionsDir, "*.ft-continuation"));
            Assert.Empty(Directory.GetFiles(profile.SessionsDir, "*.tmp"));
        }

        await RunHostAsync(cancel: true);
        await RunHostAsync(cancel: false);
        await Browser().AcknowledgeAsync(receipt, token);
        Assert.Null(await Browser().RecoverAsync(token));
    }
}
