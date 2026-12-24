using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using FingerTrap.Sidecar.Executables;
using FingerTrap.Sidecar.Settings;
using FingerTrap.Sidecar.Runtime;

namespace FingerTrap.Sidecar.PiRpc;

/// <summary>
/// One pi command's outcome, envelope stripped: <paramref name="DataJson"/>
/// is the raw JSON of the response's <c>data</c> field (null when the
/// command returns none — pi omits the key entirely rather than sending
/// null). Forwarded opaquely to the UI; the sidecar never models pi's
/// evolving payload shapes (see <see cref="PiWireEnvelope"/> rationale).
/// </summary>
internal readonly record struct RpcCommandOutcome(bool Success, string? Error, string? DataJson);

/// <summary>
/// The single consumer a <see cref="RpcPaneService"/> publishes into —
/// deliberately an interface with one target rather than a C# multicast
/// event: the pump must <em>await</em> each publish (ordering,
/// backpressure), and awaiting a multicast <c>Func&lt;…,Task&gt;</c>
/// observes only the last subscriber's task, a silent-drop trap the
/// single-target shape makes unrepresentable.
/// </summary>
internal interface IRpcPaneSink
{
    /// <summary>One relayed pi event, ceiling-guarded, verbatim otherwise.</summary>
    public Task PublishEventAsync(string sessionId, string? eventType, string json, bool truncated);

    /// <summary>
    /// The pane's child is gone. <paramref name="stderrTail"/> is
    /// operator-diagnostic text from an untrusted-ish source (extension
    /// logs reroute to stderr) — ADR-0022 applies: the UI renders it via
    /// textContent, never markup.
    /// </summary>
    public Task PublishExitAsync(string sessionId, int exitCode, string stderrTail);
}

/// <summary>Spawn parameters for one native RPC pane.</summary>
/// <param name="Cwd">Working directory for the pi child; null inherits.</param>
/// <param name="SessionPath">
/// Session to resume via spawn-time <c>--session</c> — selection is a
/// spawn-time CLI concern per docs/rpc-contract.md, so the field exists on
/// the wire from slice 2 even though the session browser (slice 5) is its
/// first setter. Null starts a fresh session.
/// </param>
/// <param name="Env">Additive environment overrides; see
/// <see cref="PiRpcClientOptions.EnvironmentOverrides"/>.</param>
/// <param name="RequestedPath">Explicit pi executable override.</param>
internal sealed record RpcPaneSpawnOptions(
    string? Cwd,
    string? SessionPath,
    IReadOnlyDictionary<string, string>? Env,
    string? RequestedPath = null);

/// <summary>
/// Session-keyed owner of <see cref="PiRpcClient"/> instances for native
/// RPC panes (ADR-0025 decisions 1 and 3, FT-2 slice 2) — the RPC sibling
/// of <see cref="Pty.PtyService"/>. The relay is thin: one sequential pump
/// task per session reads the client's event channel and <em>awaits</em>
/// each publish into the attached <see cref="IRpcPaneSink"/>. Ordering is
/// structural (one pump, awaited publishes) rather than an undocumented
/// property of the transport — StreamJsonRpc guarantees write integrity,
/// not order — and a slow UI consumer stalls the pump, the client's
/// bounded channel, the read loop, and finally the pi child's own stdout
/// writes: the backpressure chain the slice-1 supervisor built stays
/// intact through the last hop.
/// </summary>
internal sealed class RpcPaneService : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, PaneEntry> _sessions = new(StringComparer.Ordinal);
    private readonly PiSettings? _piSettings;
    private readonly PiLaunchContextResolver _launchResolver;
    private readonly RpcChildRegistry? _childRegistry;
    private volatile IRpcPaneSink? _sink;
    private readonly Lock _lifecycle = new();
    private readonly TaskCompletionSource _spawnsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> _spawning = new(StringComparer.Ordinal);
    internal Func<string, Task>? BeforeRegistrationAsync { get; init; }
    private bool _disposed;

    /// <param name="piSettings">Same injected-settings pattern as
    /// <see cref="Pty.PtyService"/>: read once, in Program.cs.</param>
    /// <param name="childRegistry">
    /// Crash-reap registry (#124): spawned children are recorded here and
    /// removed on clean exit, so a sidecar crash leaves a trail the next
    /// launch reaps. Defaults to the app-data-backed registry.
    /// </param>
    public RpcPaneService(PiSettings? piSettings = null, RpcChildRegistry? childRegistry = null,
        PiLaunchContextResolver? launchResolver = null)
    {
        _piSettings = piSettings;
        _launchResolver = launchResolver ?? new PiLaunchContextResolver();
        _childRegistry = childRegistry ?? RpcChildRegistry.ForLaunch(piSettings, _launchResolver);
    }

    /// <summary>
    /// Wires the single publish target — the RPC-pane analog of
    /// <c>RpcSurface.AttachRpc</c>. Pass null on surface teardown so a
    /// disposed sink can never be invoked into.
    /// </summary>
    public void AttachSink(IRpcPaneSink? sink)
    {
        _sink = sink;
    }

    /// <summary>
    /// Resolves pi (shared chain — <see cref="PiExecutableResolver"/>),
    /// spawns <c>pi --mode rpc</c> for the session, awaits the hello ready
    /// gate, and starts its pump. Gating here (never inside the client's
    /// send paths) means a child that dies before hello — the ADR-0026
    /// missing-cwd exit-1 case, which exits before the JSONL channel is up —
    /// throws <see cref="PiProcessExitedException"/> from this call, i.e.
    /// as an <c>rpc/spawn</c> JSON-RPC error the UI renders as a failed
    /// pane, instead of arriving later via the <c>rpc/exit</c> notification.
    /// The spawn-time/mid-session distinction is positional by design:
    /// same exception type, different arrival path. A pre-hello pin costs
    /// one <see cref="PiRpcClientOptions.HelloGrace"/> wait and then
    /// behaves exactly as before the handshake existed.
    /// </summary>
    public async Task<PiHelloInfo?> SpawnAsync(string sessionId, RpcPaneSpawnOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(options);
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.ContainsKey(sessionId) || !_spawning.Add(sessionId))
                throw new InvalidOperationException($"rpc pane '{sessionId}' is already active");
        }

        try
        {
            return await SpawnCoreAsync(sessionId, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycle)
            {
                _spawning.Remove(sessionId);
                if (_spawning.Count == 0 && _disposed) _spawnsDrained.TrySetResult();
            }
        }
    }

    private async Task<PiHelloInfo?> SpawnCoreAsync(string sessionId, RpcPaneSpawnOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!RpcChildRegistry.IsValidSessionId(sessionId))
            throw new ArgumentException("RPC session ID must be nonblank, at most 256 UTF-16 code units and free of control characters.", nameof(sessionId));

        var context = _launchResolver.Resolve(_piSettings, rpc: true, options.RequestedPath,
            options.Cwd, options.SessionPath, options.Env, cancellationToken);

        var client = PiRpcClient.Start(new PiRpcClientOptions
        {
            ExecutablePath = context.Executable,
            Arguments = context.Arguments,
            WorkingDirectory = context.WorkingDirectory,
            EnvironmentMode = context.EnvironmentMode,
            EnvironmentOverrides = context.Environment,
        });

        PiHelloInfo? hello;
        try
        {
            // Ready gate: hello, legacy-grace expiry (null — proceed), a
            // protocol refusal, or died-before-hello. Fault paths never
            // leave a pane entry behind. The hello (null on a legacy pin) is
            // returned so the header can show which pi is running (#150).
            hello = await client.WaitForHelloAsync(cancellationToken).ConfigureAwait(false);
            if (BeforeRegistrationAsync is not null)
                await BeforeRegistrationAsync(sessionId).ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        // Register before exposing the pane to commands or exit pumps.
        // A failed write must leave no active, untracked session.
        var entry = new PaneEntry(client) { ChildPid = client.ProcessId };
        if (_childRegistry is null || client.ProcessStartTimeUtc is not DateTime childStart
            || !_childRegistry.Register(entry.ChildPid, childStart, sessionId))
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Could not register RPC child for crash recovery. Retry after contention clears. If this persists, verify registry access and reconcile live children before repair.");
        }

        // Admission and closure are mutually exclusive. A late child
        // shuts down independently, without waiting for unrelated spawns.
        lock (_lifecycle)
        {
            if (!_disposed)
            {
                // The ID is reserved by this spawn until its finally block.
                _sessions[sessionId] = entry;
                entry.PumpTask = Task.Run(() => PumpEventsAsync(sessionId, client), CancellationToken.None);
                entry.Retirement = Task.Run(() => RetireAsync(sessionId, entry), CancellationToken.None);
                entry.ExitTask = Task.Run(() => PumpExitAsync(sessionId, entry), CancellationToken.None);
                return hello;
            }
        }

        await client.DisposeAsync().ConfigureAwait(false);
        // Preserve recovery authority if bounded disposal could not confirm exit.
        if (client.Exited.IsCompletedSuccessfully) _childRegistry.Unregister(entry.ChildPid, childStart);
        throw new ObjectDisposedException(nameof(RpcPaneService));
    }

    /// <summary>
    /// Thin passthrough of a <c>prompt</c> command; returns the ack
    /// response. Queue modeling and <c>agent_settled</c> composition are
    /// the slice-3 composer's job, not the relay's.
    /// </summary>
    public Task<PiRpcResponse> SendPromptAsync(string sessionId, string parametersJson, CancellationToken cancellationToken)
    {
        return GetEntry(sessionId).Client.SendAsync("prompt", parametersJson, cancellationToken);
    }

    /// <summary>
    /// Generic command passthrough behind the per-command typed surface
    /// (FT-2 slice 3b): the one place that talks the pi command wire —
    /// sends, strips the response envelope down to <c>data</c>, and
    /// ceilings the payload. The <see cref="RpcEventGuard"/> ceiling is
    /// reused because both legs share the UI transport's 4 MB frame
    /// limit; unlike the notification path there is a proper error
    /// channel here, so an oversized response becomes a failed command,
    /// never a substitute marker a typed caller was not coded for.
    /// </summary>
    public async Task<RpcCommandOutcome> SendCommandAsync(
        string sessionId, string command, string? parametersJson, CancellationToken cancellationToken)
    {
        var response = await GetEntry(sessionId).Client
            .SendAsync(command, parametersJson, cancellationToken)
            .ConfigureAwait(false);
        if (!response.Success)
        {
            return new RpcCommandOutcome(false, response.Error, null);
        }

        var dataJson = ExtractDataJson(response.Json);
        if (dataJson is not null
            && Encoding.UTF8.GetByteCount(dataJson) > RpcEventGuard.MaxNotificationPayloadBytes)
        {
            return new RpcCommandOutcome(
                false, $"response payload for '{command}' exceeds the relay ceiling", null);
        }

        return new RpcCommandOutcome(true, null, dataJson);
    }

    /// <summary>
    /// Answers a pending <c>extension_ui_request</c> dialog (FT-2 slice 4).
    /// Unlike <see cref="SendCommandAsync"/> this is a one-way stdin
    /// message — pi emits no response frame, and the id on the wire is the
    /// original request's pi-assigned id echoed back — so there is nothing
    /// to await beyond the write (docs/rpc-contract.md).
    /// </summary>
    public Task SendExtensionUiResponseAsync(
        string sessionId, string requestId, string? parametersJson, CancellationToken cancellationToken)
    {
        return GetEntry(sessionId).Client
            .SendMessageAsync("extension_ui_response", requestId, parametersJson, cancellationToken);
    }

    private static string? ExtractDataJson(string responseLine)
    {
        using var document = JsonDocument.Parse(responseLine);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("data", out var data)
                ? data.GetRawText()
                : null;
    }

    /// <summary>
    /// Ends a pane's child via the full shutdown ladder. Idempotent like
    /// <c>pty/kill</c>: an unknown or already-dead session is success, so
    /// close-pane never races the child's own exit.
    /// </summary>
    public async Task KillAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (_sessions.TryGetValue(sessionId, out var entry))
        {
            await entry.Client.ShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Stop admission first. Every started spawn must either dispose its
        // child or publish it to the shutdown snapshot, even under contention.
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            if (_spawning.Count == 0) _spawnsDrained.TrySetResult();
        }
        // Start existing shutdown ladders immediately. A blocked registration
        // must not consume the desktop shell's shutdown budget first.
        var entries = _sessions.Values.ToArray();
        _sessions.Clear();
        var shutdown = Task.WhenAll(entries.Select(entry => DisposeOneAsync(entry.Client)));
        await Task.WhenAll(_spawnsDrained.Task, shutdown).ConfigureAwait(false);

        // Exited completes before the registry write. Drain confirmed exits
        // without waiting for a disconnected UI or forgetting an unconfirmed
        // child. One shared deadline leaves room for PTY cleanup in the shell.
        var retirements = entries.Where(entry => entry.Client.Exited.IsCompletedSuccessfully)
            .Select(entry => entry.Retirement);
        try
        {
            await Task.WhenAll(retirements).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A blocked registry remains available to the next startup reap.
        }
    }

    private static async Task DisposeOneAsync(PiRpcClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort teardown during process shutdown; one wedged child
            // must not block the others or the process exit.
        }
    }

    private PaneEntry GetEntry(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            throw new InvalidOperationException($"rpc pane '{sessionId}' is not active");
        }

        return entry;
    }

    private async Task PumpEventsAsync(string sessionId, PiRpcClient client)
    {
        try
        {
            await foreach (var piEvent in client.Events.ReadAllAsync().ConfigureAwait(false))
            {
                var sink = _sink;
                if (sink is null)
                {
                    // No UI attached (startup race) — drop rather than queue:
                    // the channel is the only buffer this design allows.
                    continue;
                }

                var (json, truncated) = RpcEventGuard.EnforceCeiling(piEvent.Json, piEvent.Type);
                await sink.PublishEventAsync(sessionId, piEvent.Type, json, truncated).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The UI/transport is gone; the process is exiting anyway
            // (Program.cs awaits rpc.Completion). Stop relaying rather than
            // fault an unobserved background task.
        }
    }

    private async Task RetireAsync(string sessionId, PaneEntry entry)
    {
        await entry.Client.Exited.ConfigureAwait(false);
        // The child is gone (clean exit or killed): drop its reap entry so a
        // future launch does not chase a dead pid (#124).
        if (entry.Client.ProcessStartTimeUtc is DateTime started) _childRegistry?.Unregister(entry.ChildPid, started);

        // Keep the ID reserved through any wait for the registry lock.
        _sessions.TryRemove(sessionId, out _);
    }

    private async Task PumpExitAsync(string sessionId, PaneEntry entry)
    {
        await entry.Retirement.ConfigureAwait(false);
        var client = entry.Client;
        var fault = await client.Exited.ConfigureAwait(false);
        var sink = _sink;
        if (sink is not null)
        {
            try
            {
                await sink.PublishExitAsync(sessionId, fault.ExitCode, fault.StderrTail).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort; likely already tearing down.
            }
        }

        await DisposeOneAsync(client).ConfigureAwait(false);
    }

    private sealed class PaneEntry
    {
        public PaneEntry(PiRpcClient client)
        {
            Client = client;
        }

        public PiRpcClient Client { get; }

        public int ChildPid { get; set; }

        public Task? PumpTask { get; set; }

        public Task Retirement { get; set; } = Task.CompletedTask;

        public Task? ExitTask { get; set; }
    }
}
