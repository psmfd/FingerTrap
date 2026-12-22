using FingerTrap.Sidecar.Abstractions;
using FingerTrap.Sidecar.Ipc;
using FingerTrap.Sidecar.Pty;
using FingerTrap.Sidecar.Sessions;
using FingerTrap.Sidecar.Settings;
using FingerTrap.Sidecar.Status;
using Nerdbank.Streams;
using Newtonsoft.Json.Serialization;
using StreamJsonRpc;

#if FINGERTRAP_MANAGED_QUALIFICATION
// Standalone fixture mode exits before RPC framing, child reaping or pane setup.
if (args is ["--continuation-recovery", ..])
    return await FingerTrap.Sidecar.Qualification.Recovery.RunAsync(args);
#endif

// stdout is owned by the JSON-RPC framing — any Console.Write here corrupts
// the stream. All status output goes to stderr (ADR-0002).
Console.Error.WriteLine("fingertrap-sidecar: starting");

// Inbound frames pass a Content-Length ceiling before StreamJsonRpc sees
// them (ADR-0022): the declared length is attacker-influenceable once
// provider payloads share the channel, and nothing in the RPC stack bounds
// it. A breach is connection-fatal (IOException), same posture as any other
// framing corruption.
var stdio = FullDuplexStream.Splice(
    new FrameCeilingStream(Console.OpenStandardInput()),
    Console.OpenStandardOutput());

var formatter = new JsonMessageFormatter();
formatter.JsonSerializer.ContractResolver = new CamelCasePropertyNamesContractResolver();

var handler = new HeaderDelimitedMessageHandler(stdio, stdio, formatter);

// Settings are read exactly once per process (N-1, #52). A missing file is a
// supported state and yields defaults; a file that exists but cannot be used
// is fatal here rather than silently ignored, because a typo'd settings file
// that appears to work is the failure ADR-0013 already rejected once for
// FINGERTRAP_PANE_KIND. Reported on stderr — stdout is the RPC framing.
FingerTrapSettings settings;
try
{
#if FINGERTRAP_MANAGED_QUALIFICATION
    settings = SettingsLoader.LoadFrom(args.Length is 7 or 8 ? args[6]
        : throw new ArgumentException("qualification requires an explicit settings fixture"));
#else
    settings = SettingsLoader.Load();
#endif
}
catch (SettingsException ex)
{
    Console.Error.WriteLine($"fingertrap-sidecar: {ex.Message}");
    return 1;
}

// Recover the operator's login-shell PATH so pane children — pi and the
// extensions it spawns (github-read, repo-dash → gh) — can find
// user-installed tools when the app was launched from Finder/Launchpad with
// the bare launchd PATH (#155/#77). Shell panes get this via -l already; pi
// panes spawn by absolute path with no shell, so applying it to this process
// is what makes their inherited PATH correct. Fails soft — a broken profile
// leaves PATH untouched.
#if !FINGERTRAP_MANAGED_QUALIFICATION
FingerTrap.Sidecar.Executables.LoginEnvironment.ApplyToProcess(TimeSpan.FromSeconds(5));
#endif

// Single platform-agnostic PtyService backed by Porta.Pty (ADR-0008);
// platform branching now lives inside the vendored library.
// ADR-0036: production supplies no managed selection; qualification remains gated.
#if FINGERTRAP_MANAGED_QUALIFICATION
// Only the separately published test host compiles this branch. The product
// assembly contains neither this selection loader nor a runtime enable switch.
var piLaunchResolver = FingerTrap.Sidecar.Qualification.Selection.Load(args, settings.Pi);
#else
var piLaunchResolver = new FingerTrap.Sidecar.Runtime.PiLaunchContextResolver();
#endif
await using var pty = new PtyService(settings.Pi, piLaunchResolver);
// Reap pi RPC children orphaned by a prior sidecar crash before spawning any
// new panes (#124): an unclean sidecar death reparents its children, which
// keep holding worktree locks and making billed LLM calls untracked. The same
// registry then tracks this run's children.
var rpcChildRegistry = FingerTrap.Sidecar.PiRpc.RpcChildRegistry.ForLaunch(settings.Pi, piLaunchResolver);
var reaped = rpcChildRegistry?.ReapOrphans() ?? 0;
if (reaped > 0)
{
    Console.Error.WriteLine($"fingertrap-sidecar: reaped {reaped} orphaned pi rpc child(ren) from a prior crash");
}

// Native RPC panes (FT-2 slice 2, ADR-0025): one pi --mode rpc child per
// attached session, relayed thin through the surface's IRpcPaneSink.
await using var rpcPanes = new FingerTrap.Sidecar.PiRpc.RpcPaneService(settings.Pi, rpcChildRegistry, piLaunchResolver);
// Provider tokens live only here, delivered by the shell over stdin
// (credentials/set, ADR-0022); status providers read them per-request.
var credentials = new CredentialCache();
await using var status = new StatusService([
    new GitHubStatusProvider(credentials, settings.Status?.Github),
    new AdoStatusProvider(credentials, settings.Status?.Ado),
    new LocalGitStatusProvider(settings.Status?.Git),
]);
// Session browser (FT-2 slice 5, ADR-0026): read-only scans of pi's session
// store and the worktree extension's durable orphan signals.
// Managed mode has no production profile browser yet. Never fall back
// to the operator's sessions or repository-wide orphan scan.
var managedMode = settings.Pi?.Mode == "managed";
var sessionStore = managedMode ? null : new SessionStore();
var worktreeReconciler = managedMode ? null : new WorktreeReconciler();
// Rust intercepts ExitRequested and sends one shell-originated shutdown
// notification. The signal lets this host leave its RPC wait and run every
// async service disposer before the shell's bounded fallback exits the app.
var shutdownRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var surface = new RpcSurface(
    pty, settings.Pane, credentials, status, settings.Keybindings, rpcPanes,
    sessionStore, worktreeReconciler,
#if FINGERTRAP_MANAGED_QUALIFICATION
    managedBrowser: args.Length == 8
        ? new ManagedSessionBrowser(new ProfileDiscovery(piLaunchResolver.ManagedProfile!,
            FingerTrap.Sidecar.Runtime.LaunchPaths.ExistingDirectory(args[7])))
        : null,
#endif
    requestShutdown: () => shutdownRequested.TrySetResult());

var rpc = new JsonRpc(handler);
rpc.AddLocalRpcTarget(surface, new JsonRpcTargetOptions
{
    MethodNameTransform = CommonMethodNameTransforms.CamelCase,
    // vscode-jsonrpc's RequestType1<T> with the default ParameterStructures.auto
    // serializes a single object arg as `params: {...}` (named). With this
    // flag, StreamJsonRpc deserializes the entire params object into the
    // method's single non-CancellationToken parameter, instead of trying to
    // match each top-level key as a separate named argument.
    UseSingleObjectParameterDeserialization = true,
});
surface.AttachRpc(rpc);
rpcPanes.AttachSink(surface);
rpc.StartListening();
status.Start();

Console.Error.WriteLine("fingertrap-sidecar: listening on stdio");
var completed = await Task.WhenAny(rpc.Completion, shutdownRequested.Task);
if (ReferenceEquals(completed, shutdownRequested.Task))
{
    Console.Error.WriteLine("fingertrap-sidecar: graceful shutdown requested");
    rpc.Dispose();
}
else
{
    await rpc.Completion;
    Console.Error.WriteLine("fingertrap-sidecar: rpc completion");
}

return 0;
