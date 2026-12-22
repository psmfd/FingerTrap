using System.Runtime.CompilerServices;
using FingerTrap.Sidecar.Runtime;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>Only enumerated profile entries reach the read boundary.</summary>
internal sealed class ProfileFiles(RuntimeProfile profile, Action<string>? opening)
{
    private readonly string _application = Path.GetDirectoryName(Path.GetDirectoryName(profile.Root)!)!;

    internal sealed record Snapshot(string Path, DateTime ModifiedUtc, SingleLinkFile.Identity Identity, byte[] Bytes);

    internal const int SessionLimit = 8 * 1024 * 1024;

    public IAsyncEnumerable<Snapshot> Sessions(CancellationToken token, int reservedBytes = 0) =>
        ReadAsync(SessionPaths(reservedBytes > 0, token), SessionLimit, token, reservedBytes);

    public IAsyncEnumerable<Snapshot> Manifests(CancellationToken token) =>
        ReadAsync(Entries(profile.WorktreeManifestsDir, token)
            .Where(path => path.EndsWith(".json", StringComparison.Ordinal)), 64 * 1024, token);

    private IEnumerable<string> SessionPaths(bool reserveSession, CancellationToken token)
    {
        var count = reserveSession ? 1 : 0;
        // Explicit --session-dir writes flat files. Also read the existing
        // per-workspace layout, sharing one cap across both sources.
        foreach (var entry in Entries(profile.SessionsDir, token))
        {
            IEnumerable<string> candidates = Directory.Exists(entry) ? Entries(entry, token) : [entry];
            foreach (var file in candidates)
            {
                if (!file.EndsWith(".jsonl", StringComparison.Ordinal)) continue;
                // A partial listing cannot establish unique session ownership.
                if (++count > SessionStore.DefaultDeepParseCap) throw new InvalidDataException("Session limit exceeded.");
                yield return file;
            }
        }
    }

    private IEnumerable<string> Entries(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckPath(directory);
        var count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            if (++count > SessionStore.DefaultDeepParseCap) throw new InvalidDataException("Directory limit exceeded.");
            LaunchPaths.RejectLink(entry);
            yield return entry;
        }
    }

    private void CheckPath(string path)
    {
        LaunchPaths.RejectLink(_application);
        var current = _application;
        foreach (var part in Path.GetRelativePath(_application, path).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            LaunchPaths.RejectLink(current);
        }
    }

    private async IAsyncEnumerable<Snapshot> ReadAsync(
        IEnumerable<string> paths, int limit, [EnumeratorCancellation] CancellationToken token, int reservedBytes = 0)
    {
        // Limit aggregate work as well as individual line/file allocations.
        var remaining = 64 * 1024 * 1024 - reservedBytes;
        foreach (var path in paths)
        {
            var snapshot = await ReadFileAsync(path, Math.Min(remaining, limit), token).ConfigureAwait(false);
            remaining -= snapshot.Bytes.Length;
            yield return snapshot;
        }
    }

    private async Task<Snapshot> ReadFileAsync(string path, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        opening?.Invoke(path);
        CheckPath(path);
        using var handle = SingleLinkFile.Open(path, FileShare.ReadWrite | FileShare.Delete, out var identity);
        CheckPath(path);
        var length = RandomAccess.GetLength(handle);
        if (length > limit) throw new InvalidDataException("Profile file exceeds the discovery limit.");
        var bytes = new byte[(int)length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = await RandomAccess.ReadAsync(handle, bytes.AsMemory(offset), offset, token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Profile file truncated during discovery.");
            offset += read;
        }

        return new Snapshot(path, File.GetLastWriteTimeUtc(handle), identity, bytes);
    }
}
