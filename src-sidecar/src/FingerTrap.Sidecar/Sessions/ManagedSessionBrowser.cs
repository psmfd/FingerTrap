using System.Security.Cryptography;
using FingerTrap.Sidecar.Ipc;
using FingerTrap.Sidecar.Runtime;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>One host-selected profile, runtime and workspace per browser.
/// References expire on refresh, browser replacement or process restart.</summary>
internal sealed class ManagedSessionBrowser(ProfileDiscovery discovery)
{
    private sealed record Binding(string Path, string Id, ProfileDiscovery.Version Version);
    private readonly Lock _gate = new();
    private static readonly SemaphoreSlim Publication = new(1, 1);
    private Dictionary<string, Binding> _current = new(StringComparer.Ordinal);

    public async Task<SessionsListResult> ListAsync(CancellationToken token)
    {
        var next = new Dictionary<string, Binding>(StringComparer.Ordinal);
        lock (_gate) _current = next;

        var (rows, versions, _) = await ScanAsync(token).ConfigureAwait(false);
        var refs = rows.ToDictionary(r => r.SessionPath!,
            _ => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), StringComparer.Ordinal);
        var projected = new List<SessionSummary>();
        lock (_gate)
        {
            if (_current != next) throw new InvalidOperationException("Listing superseded. Refresh sessions.");
            foreach (var row in rows)
            {
                var path = row.SessionPath!;
                var reference = refs[path];
                next.Add(reference, new Binding(path, row.Id, versions[path]));
                projected.Add(row with
                {
                    SessionPath = null,
                    ParentSessionPath = null,
                    SessionRef = reference,
                    ParentSessionRef = row.ParentSessionPath is { } parent ? refs[parent] : null,
                });
            }
        }

        return new SessionsListResult(projected, projected.Count, 0);
    }

    public Task ValidateAsync(string reference, CancellationToken token) =>
        ResolveAsync(reference, claim: false, token);

    // Internal only. Neither the RPC response nor the listing contains history.
    internal async Task<ManagedSessionHistory> TakeHistoryAsync(string reference, CancellationToken token) =>
        await ResolveAsync(reference, claim: true, token).ConfigureAwait(false) ?? throw InvalidReference();

    private async Task<ManagedSessionHistory?> ResolveAsync(string reference, bool claim, CancellationToken token)
    {
        Binding binding;
        lock (_gate)
        {
            if (!_current.TryGetValue(reference, out var found)) throw InvalidReference();
            binding = found;
        }

        var (rows, versions, bytes) = await ScanAsync(token, claim ? binding.Path : null).ConfigureAwait(false);
        // The listing parser deliberately tolerates broken lines. A transfer
        // must reject ambiguous framing rather than silently omit history.
        if (claim && (bytes is null || !ManagedSessionHistory.IsFramed(bytes, token))) throw InvalidReference();
        var row = rows.SingleOrDefault(r => r.SessionPath == binding.Path);
        lock (_gate)
        {
            if (row is null || row.Id != binding.Id || row.CwdMissing
                || versions[binding.Path] != binding.Version
                || !_current.TryGetValue(reference, out var current) || !ReferenceEquals(binding, current))
            {
                throw InvalidReference();
            }

            token.ThrowIfCancellationRequested();
            if (!claim) return null;
            _current.Remove(reference);
            var generation = _current;
            return new ManagedSessionHistory(discovery.Profile.Id, discovery.Profile.RuntimeId,
                discovery.Workspace, binding.Id, binding.Version.Digest, bytes!,
                cancellation => CheckBaseAsync(binding, generation, cancellation),
                (branch, cancellation) => PublishAsync(binding, generation, branch, cancellation));
        }
    }

    private async Task CheckBaseAsync(Binding binding, Dictionary<string, Binding> generation, CancellationToken token)
    {
        var (rows, versions, _) = await ScanAsync(token).ConfigureAwait(false);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_current != generation || !versions.TryGetValue(binding.Path, out var version)
                || version != binding.Version
                || !rows.Any(row => row.SessionPath == binding.Path && row.Id == binding.Id && !row.CwdMissing))
                throw InvalidReference();
        }
    }

    private async Task PublishAsync(Binding binding, Dictionary<string, Binding> generation,
        SessionContinuation branch, CancellationToken token)
    {
        // Serialize this host's capacity checks. Independent Pi writers never lose their file.
        await Publication.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await CheckBaseAsync(binding, generation, token).ConfigureAwait(false);
            var directory = discovery.Profile.SessionsDir;
            var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
            var destination = Path.Combine(directory, branch.Id + ".jsonl");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var stream = new FileStream(temporary, options);
            var published = false;
            try
            {
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(branch.Bytes, token).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                // The staging file occupies the final directory slot but is invisible to session readers.
                var (rows, versions, _) = await ScanAsync(token, reservedBytes: branch.Bytes.Length).ConfigureAwait(false);
                LaunchPaths.RejectLink(temporary);
                using var handle = SingleLinkFile.Open(temporary, FileShare.Read | FileShare.Delete, out _);
                if (RandomAccess.GetLength(handle) != branch.Bytes.Length) throw InvalidReference();
                using var staged = new FileStream(handle, FileAccess.Read);
                var contents = new byte[branch.Bytes.Length];
                await staged.ReadExactlyAsync(contents, token).ConfigureAwait(false);
                if (!branch.Bytes.Span.SequenceEqual(contents)) throw InvalidReference();
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_current != generation || !versions.TryGetValue(binding.Path, out var version)
                        || version != binding.Version || rows.Any(row => row.Id == branch.Id)) throw InvalidReference();
                    File.Move(temporary, destination, overwrite: false);
                    published = true;
                }
            }
            finally
            {
                if (!published) File.Delete(temporary);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw InvalidReference();
        }
        finally
        {
            Publication.Release();
        }
    }

    private async Task<(IReadOnlyList<SessionSummary>, Dictionary<string, ProfileDiscovery.Version>, byte[]?)>
        ScanAsync(CancellationToken token, string? selected = null, int reservedBytes = 0)
    {
        var versions = new Dictionary<string, ProfileDiscovery.Version>(StringComparer.Ordinal);
        try
        {
            byte[]? history = null;
            var rows = await discovery.ListSessionsAsync(token, (path, version, bytes) =>
            {
                versions.Add(path, version);
                if (path == selected) history = bytes;
            }, reservedBytes).ConfigureAwait(false);
            return (rows, versions, history);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Filesystem exceptions may include private storage paths.
            throw InvalidReference();
        }
    }

    private static InvalidOperationException InvalidReference() =>
        new("Managed session unavailable. Refresh sessions.");
}
