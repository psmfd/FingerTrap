using System.Security.Cryptography;
using FingerTrap.Sidecar.Ipc;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>One host-selected profile, runtime and workspace per browser.
/// References expire on refresh, browser replacement or process restart.</summary>
internal sealed class ManagedSessionBrowser(ProfileDiscovery discovery)
{
    private sealed record Binding(string Path, string Id, ProfileDiscovery.Version Version);
    private readonly Lock _gate = new();
    private Dictionary<string, Binding> _current = new(StringComparer.Ordinal);

    public async Task<SessionsListResult> ListAsync(CancellationToken token)
    {
        var next = new Dictionary<string, Binding>(StringComparer.Ordinal);
        lock (_gate) _current = next;

        var (rows, versions) = await ScanAsync(token).ConfigureAwait(false);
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

    public async Task ValidateAsync(string reference, CancellationToken token)
    {
        Binding binding;
        lock (_gate)
        {
            if (!_current.TryGetValue(reference, out var found)) throw InvalidReference();
            binding = found;
        }

        var (rows, versions) = await ScanAsync(token).ConfigureAwait(false);
        var row = rows.SingleOrDefault(r => r.SessionPath == binding.Path);
        lock (_gate)
        {
            if (row is null || row.Id != binding.Id || row.CwdMissing
                || versions[binding.Path] != binding.Version
                || !_current.TryGetValue(reference, out var current) || !ReferenceEquals(binding, current))
            {
                throw InvalidReference();
            }
        }
    }

    private async Task<(IReadOnlyList<SessionSummary>, Dictionary<string, ProfileDiscovery.Version>)>
        ScanAsync(CancellationToken token)
    {
        var versions = new Dictionary<string, ProfileDiscovery.Version>(StringComparer.Ordinal);
        try
        {
            var rows = await discovery.ListSessionsAsync(token, versions.Add).ConfigureAwait(false);
            return (rows, versions);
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
