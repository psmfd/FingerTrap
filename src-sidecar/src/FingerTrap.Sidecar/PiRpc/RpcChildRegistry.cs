using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FingerTrap.Sidecar.Runtime;
using FingerTrap.Sidecar.Settings;

namespace FingerTrap.Sidecar.PiRpc;

/// <summary>
/// Crash-safe reap-on-restart registry for <c>pi --mode rpc</c> children
/// (#124). If the sidecar dies uncleanly between spawning a child and shutting
/// it down, the child is reparented and keeps running — holding worktree
/// locks and making live, operator-billed LLM calls with no supervisor.
/// macOS has no parent-death-signal, so this cannot be prevented purely
/// child-side; instead each child is recorded at spawn and reaped by the next
/// sidecar launch.
/// </summary>
/// <remarks>
/// Every entry records the child <em>and</em> its owning sidecar, each keyed
/// by pid + process start time. Start time dodges PID reuse — a bare stored
/// pid can point at an unrelated process after wrap-around, so nothing is ever
/// killed on pid alone. The owner key makes reaping safe under concurrent
/// sidecars (#102): a startup only reaps children whose owning sidecar is
/// dead, never a live sibling instance's panes.
/// </remarks>
internal sealed class RpcChildRegistry
{
    internal sealed record Entry(
        int Pid,
        long StartTimeUtcTicks,
        string SessionId,
        int OwnerPid,
        long OwnerStartTimeUtcTicks,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProfileId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RuntimeId = null);

    // Be conservative when deciding whether the owner could still be alive.
    // A destructive child match below requires exact ticks.
    private static readonly long OwnerToleranceTicks = TimeSpan.FromSeconds(2).Ticks;
    private const int MaxBytes = 1024 * 1024;
    private const int MaxEntries = 4096;

    // Only locally observed exits. A failed write leaves them queued for
    // the next update by this owner, including the next pane admission.
    private readonly ConcurrentDictionary<(int Pid, long Start), byte> _pendingExits = new();
    private readonly string _path;
    private readonly Func<int, DateTime?> _startTimeProbe;
    private readonly Action<int>? _kill;
    private readonly int _ownerPid;
    private readonly long _ownerStartTicks;
    private readonly RuntimeProfile? _profile;

    // A blocked managed launch has no registry. Never read the operator's
    // recovery file on behalf of an unavailable managed selection.
    internal static RpcChildRegistry? ForLaunch(PiSettings? settings, PiLaunchContextResolver resolver)
    {
        if (settings?.Mode != "managed") return new RpcChildRegistry();
        var profile = resolver.ManagedProfile;
        return profile is not null && profile.Id == settings.ProfileId && profile.RuntimeId == settings.RuntimeId
            ? new RpcChildRegistry(profile: profile) : null;
    }

    internal static string ManagedPath(RuntimeProfile profile)
    {
        // Keep supervisor state outside child-writable profile directories.
        // Neither validated identifier can contain the underscore separator.
        var app = Path.GetDirectoryName(Path.GetDirectoryName(profile.Root)!)!;
        return Path.Combine(app, $"rpc-children_{profile.Id}_{profile.RuntimeId}.json");
    }

    /// <param name="path">Registry file (default: the app-data fingertrap dir).</param>
    /// <param name="startTimeProbe">
    /// Returns a live pid's start time (UTC), or null when the pid is not
    /// alive. Injectable so the reap logic is testable without real processes.
    /// </param>
    /// <param name="kill">Kills a pid's whole tree. Injectable for tests.</param>
    /// <param name="owner">
    /// This sidecar's identity (pid + start). Defaults to the current process.
    /// </param>
    /// <param name="profile">Host-selected scope, independent of environment overrides.</param>
    public RpcChildRegistry(
        string? path = null,
        Func<int, DateTime?>? startTimeProbe = null,
        Action<int>? kill = null,
        (int Pid, DateTime StartUtc)? owner = null,
        RuntimeProfile? profile = null)
    {
        _profile = profile;
        _path = profile is null ? path ?? DefaultPath() : ManagedPath(profile);
        _startTimeProbe = startTimeProbe ?? DefaultStartTimeProbe;
        _kill = kill;
        var resolvedOwner = owner ?? (Environment.ProcessId, CurrentStartTime());
        _ownerPid = resolvedOwner.Item1;
        _ownerStartTicks = resolvedOwner.Item2.Ticks;
    }

    public bool Register(int childPid, DateTime childStartUtc, string sessionId)
    {
        var entry = new Entry(childPid, childStartUtc.Ticks, sessionId, _ownerPid, _ownerStartTicks,
            _profile?.Id, _profile?.RuntimeId);
        if (!IsValid(entry)) return false;
        return Update(entries =>
        {
            entries.RemoveAll(e => e.Pid == childPid);
            entries.Add(entry);
            return true;
        });
    }

    public void Unregister(int childPid, DateTime childStartUtc)
    {
        _pendingExits.TryAdd((childPid, childStartUtc.Ticks), 0);
        Update(static _ => false);
    }

    public int ReapOrphans()
    {
        var killed = 0;
        Update(entries => entries.RemoveAll(entry =>
        {
            try
            {
                var owner = _startTimeProbe(entry.OwnerPid);
                if (owner.HasValue && Math.Abs(owner.Value.Ticks - entry.OwnerStartTimeUtcTicks) <= OwnerToleranceTicks)
                    return false;

                // Doubt about a live owner must preserve the entry. For the
                // child require exact identity before any destructive action.
                var child = _startTimeProbe(entry.Pid);
                if (child?.Ticks != entry.StartTimeUtcTicks) return true;
                if (_kill is null) DefaultKill(entry);
                else _kill(entry.Pid);
                killed++;
                return true;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or UnauthorizedAccessException
                or InvalidOperationException or IOException or NotSupportedException or ArgumentException or AggregateException)
            {
                // Partial tree termination may have stopped the root.
                // Preserve the entry and recheck identity on the next pass.
                return false;
            }
        }) > 0);
        return killed;
    }

    // The data file is atomically replaced. Lock a stable sibling for the
    // entire read/modify/write, including the orphan decision. Never unlink
    // the lock file while other processes may be waiting on its inode.
    private bool Update(Func<List<Entry>, bool> change)
    {
        try
        {
            if (_profile is null && Path.GetDirectoryName(_path) is { Length: > 0 } dir)
                Directory.CreateDirectory(dir);
            var lockPath = _path + ".lock";
            if (new FileInfo(lockPath).LinkTarget is not null || new FileInfo(_path).LinkTarget is not null)
                throw new IOException("Invalid recovery path");
            using var lease = Acquire(lockPath);
            var entries = Read();
            // Snapshot under the lease. A concurrent exit outside this
            // snapshot remains queued until its own update obtains the lock.
            var exits = _pendingExits.Keys.ToHashSet();
            var removed = entries.RemoveAll(e => e.OwnerPid == _ownerPid
                && e.OwnerStartTimeUtcTicks == _ownerStartTicks
                && exits.Contains((e.Pid, e.StartTimeUtcTicks)));
            if (change(entries) || removed > 0) Write(entries);
            foreach (var exit in exits) _pendingExits.TryRemove(exit, out _);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or JsonException)
        {
            ReportInvalidState();
            return false;
        }
    }

    private static FileStream Acquire(string path)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(10);
            }
        }
    }

    private FileStream OpenRegistry()
    {
        if (_profile is null)
            return new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        // Distinguish an absent registry from a failed native file check.
        _ = File.GetAttributes(_path);
        return new FileStream(SingleLinkFile.Open(_path, FileShare.Read, out _), FileAccess.Read);
    }

    private List<Entry> Read()
    {
        try
        {
            using var stream = OpenRegistry();
            var buffer = new byte[MaxBytes + 1];
            var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (count > MaxBytes) throw new IOException("Oversized recovery registry");

            using var document = JsonDocument.Parse(buffer.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > MaxEntries)
            {
                throw new IOException("Invalid recovery registry");
            }

            var entries = new List<Entry>();
            var invalid = false;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                try
                {
                    var entry = element.Deserialize<Entry>();
                    if (entry is not null && (entry.ProfileId != _profile?.Id || entry.RuntimeId != _profile?.RuntimeId))
                        throw new IOException("Recovery scope mismatch");
                    if (entry is not null && IsValid(entry))
                    {
                        entries.Add(entry);
                    }
                    else
                    {
                        invalid = true;
                    }
                }
                catch (JsonException)
                {
                    // A valid neighboring record must survive a malformed row.
                    invalid = true;
                }
            }

            if (invalid) ReportInvalidState();
            return entries;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    private static bool IsValid(Entry entry) =>
        entry.Pid > 0 && entry.OwnerPid > 0 && entry.Pid != entry.OwnerPid
        && entry.StartTimeUtcTicks > 0 && entry.StartTimeUtcTicks <= DateTime.MaxValue.Ticks
        && entry.OwnerStartTimeUtcTicks > 0 && entry.OwnerStartTimeUtcTicks <= DateTime.MaxValue.Ticks
        && IsValidSessionId(entry.SessionId);

    internal static bool IsValidSessionId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 256 && !id.Any(char.IsControl);

    private static void ReportInvalidState() =>
        Console.Error.WriteLine("fingertrap-sidecar: orphan recovery skipped invalid or unreadable registry data");

    private void Write(List<Entry> entries)
    {
        if (entries.Count > MaxEntries) throw new IOException("Recovery registry is full");
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entries);
                if (stream.Length > MaxBytes) throw new IOException("Recovery registry is full");
            }
            File.Move(tmp, _path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    private static DateTime CurrentStartTime()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException or IOException)
        {
            // Invalid owner ticks disable registration without fabricating an identity.
            ReportInvalidState();
            return DateTime.MinValue;
        }
    }

    private static DateTime? DefaultStartTimeProbe(int pid)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
        using (process) return process.StartTime.ToUniversalTime();
    }

    private static void DefaultKill(Entry entry)
    {
        using var process = Process.GetProcessById(entry.Pid);
        if (process.StartTime.ToUniversalTime().Ticks != entry.StartTimeUtcTicks)
            throw new InvalidOperationException("RPC child identity changed");
        process.Kill(entireProcessTree: true);
    }

    private static string DefaultPath()
    {
        // Test/override seam: point the registry at a scratch file so a suite
        // (or a diagnostic run) never touches the operator's real app state.
        var overridePath = Environment.GetEnvironmentVariable("FINGERTRAP_RPC_CHILD_REGISTRY_PATH");
        if (!string.IsNullOrEmpty(overridePath))
        {
            return overridePath;
        }

        var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(root))
        {
            root = Environment.CurrentDirectory;
        }

        return Path.Combine(root, "fingertrap", "rpc-children.json");
    }
}
