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
    private readonly ContinuationJournal _journal = new(discovery);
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
            using var lease = _journal.Acquire();
            if (_journal.Read() is not null)
                throw new InvalidOperationException("Recover the pending session save before saving again.");
            var stream = discovery.Files.CreateStage(token);
            var temporary = stream.Name;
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
                    // An interruption after this point leaves a recoverable ID even
                    // when the caller never sees the result of the final move.
                    _journal.Prepare(branch);
                    discovery.Files.Publish(temporary, branch, token);
                    published = true;
                }
            }
            finally
            {
                if (!published) File.Delete(temporary);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or InvalidDataException or System.Text.Json.JsonException)
        {
            throw InvalidReference();
        }
        finally
        {
            Publication.Release();
        }
    }

    internal Task<ContinuationRecovery?> RecoverAsync(CancellationToken token) =>
        ReconcileAsync(null, token);

    internal async Task AcknowledgeAsync(ContinuationRecovery observed, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(observed);
        await ReconcileAsync(observed, token).ConfigureAwait(false);
    }

    private async Task<ContinuationRecovery?> ReconcileAsync(ContinuationRecovery? observed, CancellationToken token)
    {
        await Publication.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var lease = _journal.Acquire();
            var entry = _journal.Read();
            if (entry is null)
            {
                if (observed is not null) throw InvalidReference();
                return null;
            }

            var id = entry.SessionId.ToString("D");
            var path = discovery.Files.ContinuationPath(entry.SessionId);
            var (rows, versions, _) = await ScanAsync(token).ConfigureAwait(false);
            var row = rows.SingleOrDefault(item => item.Id == id);
            if (row is not null)
            {
                // Retiring the workspace prevents resume, but does not undo a verified publication.
                if (row.SessionPath != path || !versions.TryGetValue(path, out var version)
                    || version.Digest != entry.Digest) throw InvalidReference();
            }
            else
            {
                // A corrupt or foreign file skipped by discovery is not proof of absence.
                try
                {
                    _ = File.GetAttributes(path);
                    throw InvalidReference();
                }
                catch (FileNotFoundException) { }
            }

            token.ThrowIfCancellationRequested();
            var current = new ContinuationRecovery(entry, row is not null);
            if (observed is not null)
            {
                if (observed != current) throw InvalidReference();
                _journal.Complete(entry);
            }
            return current;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or InvalidDataException or System.Text.Json.JsonException)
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
