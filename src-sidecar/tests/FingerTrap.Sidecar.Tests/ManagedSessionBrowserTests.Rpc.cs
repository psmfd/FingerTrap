using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FingerTrap.Sidecar.PiRpc;
using FingerTrap.Sidecar.Sessions;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed partial class ManagedSessionBrowserTests
{
    [Fact]
    public async Task ReadOnlyBinding_ConsumesPreflightAndChecksListingAndSource()
    {
        var (browser, file) = Create("alpha");
        async Task<Func<CancellationToken, Task>> BindAsync()
        {
            var row = Assert.Single((await browser.ListAsync(Token)).Sessions);
            var history = await browser.TakeHistoryAsync(row.SessionRef!, Token);
            using var reply = new MemoryStream();
            using var request = new ReceiptPipe(reply, header => header);
            var preflight = await history.TransferAsync(request, reply, Token);
            var check = await preflight.BindReaderAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => preflight.BindReaderAsync(Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => preflight.SaveContinuationAsync(Token));
            return check;
        }

        var current = await BindAsync();
        await current(Token);
        var newer = await BindAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => current(Token));
        await newer(Token);
        File.AppendAllText(file, "\n");
        await Assert.ThrowsAsync<InvalidOperationException>(() => newer(Token));
    }

    [Fact]
    public Task ReadOnlyRpc_RestartsAfterCrashWithoutLosingSiblingOrAcknowledgingEarly() =>
        CheckPaneCrashAsync(stageTurn: false);

    [Fact]
    public Task OfflinePane_CrashBeforePublicationDiscardsPendingTurnAndPreservesSibling() =>
        CheckPaneCrashAsync(stageTurn: true);

    private async Task CheckPaneCrashAsync(bool stageTurn)
    {
        var source = Environment.GetEnvironmentVariable("FT_TEST_PI_RPC_RECEIVER");
        Assert.SkipWhen(string.IsNullOrEmpty(source), "Opt in with the persistent Pi receiver and Node 24.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        async Task<ManagedSessionBrowser> SeedAsync(string id)
        {
            var (browser, file) = Create(id);
            var message = new { role = "user", content = id + " café", timestamp = 1 };
            File.AppendAllText(file, "\n" + JsonSerializer.Serialize(new
            {
                type = "message", id = "one", parentId = (string?)null, timestamp = "2026-01-01T00:00:00Z", message,
            }));
            await SaveFixtureAsync(Profile(id));
            return browser;
        }
        async Task<RpcReader> OpenAsync(ManagedSessionBrowser browser, string selected, ContinuationRecovery pending)
        {
            var id = pending.Record.SessionId.ToString("D");
            var row = (await browser.ListAsync(token)).Sessions.Single(item => item.Id == id);
            var history = await browser.TakeHistoryAsync(row.SessionRef!, token);
            Assert.Equal(pending.Record.Digest, history.Digest);
            return await RpcReader.StartAsync(source!, _app, selected, id, history, token);
        }

        var alpha = await SeedAsync("alpha");
        var beta = await SeedAsync("beta");
        var first = Assert.IsType<ContinuationRecovery>(await alpha.RecoverAsync(token));
        var second = Assert.IsType<ContinuationRecovery>(await beta.RecoverAsync(token));
        Assert.True(first.Published && second.Published);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            // If the profile guard regresses, reap the child before the assertion fails.
            await using var unexpected = await OpenAsync(alpha, "beta", first);
        });
        await using var a = await OpenAsync(alpha, "alpha", first);
        await using var b = await OpenAsync(beta, "beta", second);
        await a.VerifyMessagesAsync("alpha", token);
        await b.VerifyMessagesAsync("beta", token);
        if (stageTurn)
        {
            await a.StageOfflineTurnAsync(token);
            Assert.Equal(first, await alpha.RecoverAsync(token));
            await b.VerifyMessagesAsync("beta", token);
        }
        await a.CrashAsync(token);
        Assert.Equal(first, await alpha.RecoverAsync(token));
        await b.VerifyMessagesAsync("beta", token);

        var restarted = new ManagedSessionBrowser(new ProfileDiscovery(Profile("alpha"), _app));
        await using var recovered = await OpenAsync(restarted, "alpha", first);
        await recovered.VerifyMessagesAsync("alpha", token);
        await recovered.VerifyMessagesAsync("alpha", token);
        await recovered.CloseAsync(token);
        await restarted.AcknowledgeAsync(first, token);
        Assert.Null(await restarted.RecoverAsync(token));

        // Refresh after dispatch but before accepting the result, then retry the stale handle.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            b.VerifyMessagesAsync("beta", token, () => beta.ListAsync(token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.VerifyMessagesAsync("beta", token));
        await b.CloseAsync(token);
        Assert.Equal(second, await beta.RecoverAsync(token));
        foreach (var home in Directory.EnumerateDirectories(_app, "home-*"))
            Assert.Empty(Directory.EnumerateFileSystemEntries(home));
    }

    // The first bounded response line is the entire receipt. Later lines belong
    // to correlated reads on this same private pipe, one outstanding at a time.
    private sealed class Handshake(Process child, IAsyncEnumerator<string> lines, MemoryStream reply) : MemoryStream
    {
        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            var input = child.StandardInput.BaseStream;
            await input.WriteAsync(GetBuffer().AsMemory(0, checked((int)Length)), cancellationToken);
            await input.FlushAsync(cancellationToken);
            if (!await lines.MoveNextAsync()) throw new InvalidDataException("Missing managed session receipt.");
            reply.Write(Encoding.UTF8.GetBytes(lines.Current));
            reply.Position = 0;
        }
    }

    private sealed class RpcReader(Process child, IAsyncEnumerator<string> lines) : IAsyncDisposable
    {
        private Func<CancellationToken, Task> _check = null!;

        public static async Task<RpcReader> StartAsync(string source, string root, string profile, string id,
            ManagedSessionHistory history, CancellationToken token)
        {
            var start = new ProcessStartInfo("node")
            {
                WorkingDirectory = root, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { Path.Combine(AppContext.BaseDirectory, "history-rpc.mjs"),
                    Path.GetFullPath(source), profile, id },
            };
            start.Environment.Clear();
            var home = Directory.CreateDirectory(Path.Combine(root, "home-" + Guid.NewGuid().ToString("N"))).FullName;
            start.Environment["HOME"] = home;
            start.Environment["USERPROFILE"] = home;
            start.Environment["FT_TEST_WORKSPACE"] = root;
            start.Environment["FT_TEST_APPLICATION_ROOT"] = root;
            var child = Process.Start(start)!;
            var lines = JsonlCodec.ReadLinesAsync(child.StandardOutput.BaseStream, 65536, token).GetAsyncEnumerator(token);
            var reader = new RpcReader(child, lines);
            try
            {
                using var reply = new MemoryStream();
                using var request = new Handshake(child, lines, reply);
                var preflight = await history.TransferAsync(request, reply, token);
                reader._check = await preflight.BindReaderAsync(token);
                return reader;
            }
            catch
            {
                await reader.DisposeAsync();
                throw;
            }
        }

        public async Task VerifyMessagesAsync(string profile, CancellationToken token, Func<Task>? afterSend = null)
        {
            await _check(token);
            var id = Guid.NewGuid().ToString("N");
            var input = child.StandardInput.BaseStream;
            await input.WriteAsync(JsonlCodec.EncodeLine(JsonSerializer.Serialize(new { type = "get_messages", id })), token);
            await input.FlushAsync(token);
            if (afterSend is not null) await afterSend();
            Assert.True(await lines.MoveNextAsync());
            await _check(token);
            using var doc = JsonDocument.Parse(lines.Current, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var response = doc.RootElement;
            Assert.Equal(id, response.GetProperty("id").GetString());
            Assert.Equal("response", response.GetProperty("type").GetString());
            Assert.Equal("get_messages", response.GetProperty("command").GetString());
            Assert.True(response.GetProperty("success").GetBoolean());
            var messages = response.GetProperty("data").GetProperty("messages");
            Assert.Equal(new[] { profile + " café", "next" },
                messages.EnumerateArray().Select(item => item.GetProperty("content").GetString()));
        }

        public async Task StageOfflineTurnAsync(CancellationToken token)
        {
            await _check(token);
            var id = Guid.NewGuid().ToString("N");
            var command = new { type = "stage_test_turn", id, content = "uncommitted alpha" };
            var input = child.StandardInput.BaseStream;
            await input.WriteAsync(JsonlCodec.EncodeLine(JsonSerializer.Serialize(command)), token);
            await input.FlushAsync(token);
            Assert.True(await lines.MoveNextAsync(), "Child exited before staging the offline turn.");
            using var doc = JsonDocument.Parse(lines.Current, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var checkpoint = doc.RootElement;
            Assert.Equal("staged", checkpoint.GetProperty("type").GetString());
            Assert.Equal(id, checkpoint.GetProperty("id").GetString());
            await _check(token);
        }

        public async Task CrashAsync(CancellationToken token)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(token);
            Assert.NotEqual(0, child.ExitCode);
        }

        public async Task CloseAsync(CancellationToken token)
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync(token);
            Assert.Equal(0, child.ExitCode);
        }

        public async ValueTask DisposeAsync()
        {
            using (child)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                await lines.DisposeAsync();
            }
        }
    }
}
