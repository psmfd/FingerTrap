using FingerTrap.Sidecar.Ipc;
using FingerTrap.Sidecar.Runtime;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>Internal, per-pane read context. No ambient roots or shared listing cache.</summary>
internal sealed class ProfileDiscovery
{
    private readonly string _workspace;
    private readonly ProfileFiles _files;

    public ProfileDiscovery(RuntimeProfile profile, string workspace, Action<string>? opening = null)
    {
        if (!Path.IsPathFullyQualified(workspace))
        {
            throw new ArgumentException("Expected a host-selected absolute workspace.", nameof(workspace));
        }

        Profile = profile;
        _workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        _files = new ProfileFiles(profile, opening);
    }

    public RuntimeProfile Profile { get; }
    internal string Workspace => _workspace;

    internal sealed record Version(SingleLinkFile.Identity Identity, string Digest);

    public async Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(CancellationToken cancellationToken,
        Action<string, Version, byte[]>? capture = null, int reservedBytes = 0)
    {
        var sessions = new List<SessionSummary>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var file in _files.Sessions(cancellationToken, reservedBytes).ConfigureAwait(false))
        {
            var snapshot = new MemoryStream(file.Bytes, writable: false);
            var row = await SessionStore.ParseStreamAsync(snapshot, file.Path, file.ModifiedUtc,
                _workspace, cancellationToken).ConfigureAwait(false);
            if (row is null) continue;
            if (!ids.Add(row.Id)) throw new InvalidDataException("Ambiguous session in this workspace.");
            capture?.Invoke(file.Path, new Version(file.Identity,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file.Bytes))), file.Bytes);
            sessions.Add(row);
        }

        // Parent references are untrusted strings. Never probe the supplied path.
        var listed = sessions.Select(s => s.SessionPath).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count; i++)
        {
            var row = sessions[i];
            if (row.ParentSessionPath is { } parent && (parent == row.SessionPath || !listed.Contains(parent)))
            {
                sessions[i] = row with { ParentSessionPath = null };
            }
        }

        sessions.Sort((left, right) => right.ModifiedAt.CompareTo(left.ModifiedAt));
        return sessions;
    }

    // Repository-wide locks and pi-wip refs have no profile identity. Do not
    // query Git, probe PIDs or infer ownership from those signals here.
    public async Task<IReadOnlyList<WorktreeReconciler.SessionManifest>> ListWorktreesAsync(
        CancellationToken cancellationToken)
    {
        var manifests = new List<WorktreeReconciler.SessionManifest>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var file in _files.Manifests(cancellationToken).ConfigureAwait(false))
        {
            using var snapshot = new MemoryStream(file.Bytes, writable: false);
            using var reader = new StreamReader(snapshot);
            var manifest = WorktreeReconciler.ParseManifest(
                await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
            if (manifest is null || manifest.Repo != _workspace) continue;
            if (!RuntimeProfile.IsIdentifier(manifest.SessionId))
                throw new InvalidDataException("Invalid worktree session ID.");

            // A bare legacy path proves no profile ownership. Omit it before
            // checking uniqueness so it cannot hide a qualified replacement.
            var root = Path.Combine(_workspace, ".worktrees");
            if (manifest.WorktreePath == Path.Combine(root, manifest.SessionId)) continue;
            if (manifest.WorktreePath != Path.Combine(root, Profile.WorktreeName(manifest.SessionId))
                || !ids.Add(manifest.SessionId))
            {
                throw new InvalidDataException("Invalid or ambiguous profile worktree.");
            }

            manifests.Add(manifest);
        }

        return manifests;
    }
}
