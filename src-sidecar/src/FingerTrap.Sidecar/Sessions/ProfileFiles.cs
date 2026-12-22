using System.Runtime.CompilerServices;
using FingerTrap.Sidecar.Runtime;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>Only enumerated profile entries reach the read boundary.</summary>
internal sealed class ProfileFiles(RuntimeProfile profile, Action<string>? opening)
{
    private readonly string _application = Path.GetDirectoryName(Path.GetDirectoryName(profile.Root)!)!;

    internal sealed record Snapshot(string Path, DateTime ModifiedUtc, SingleLinkFile.Identity Identity, byte[] Bytes);

    internal const int SessionLimit = 8 * 1024 * 1024;
    private const int ScanLimit = 64 * 1024 * 1024;
    private static readonly Lock SessionDirectory = new();

    public IAsyncEnumerable<Snapshot> Sessions(CancellationToken token, int reservedBytes = 0)
    {
        // Snapshot names only. Never hold the publication lock across an async read.
        lock (SessionDirectory)
        {
            var paths = SessionPaths(reservedBytes > 0, token).ToArray();
            return ReadAsync(paths, SessionLimit, token, reservedBytes);
        }
    }

    internal FileStream CreateStage(CancellationToken token)
    {
        var path = Path.Combine(profile.SessionsDir, $".{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        lock (SessionDirectory)
        {
            if (Entries(profile.SessionsDir, token).Count() >= SessionStore.DefaultDeepParseCap)
                throw new InvalidDataException("No directory slot for continuation.");
            token.ThrowIfCancellationRequested();
            return new FileStream(path, options);
        }
    }

    internal void Publish(string temporary, SessionContinuation branch, SingleLinkFile.Identity identity,
        CancellationToken token)
    {
        var destination = Path.Combine(profile.SessionsDir, branch.Id + ".jsonl");
        lock (SessionDirectory)
        {
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: false);
            try
            {
                // Pi can append independently during the reserved content scan. Reopen
                // every session for current lengths, including files skipped by parsing.
                var remaining = ScanLimit;
                var found = false;
                foreach (var path in SessionPaths(false, CancellationToken.None))
                {
                    CheckPath(path);
                    using var handle = SingleLinkFile.Open(path, FileShare.ReadWrite | FileShare.Delete, out var current);
                    var size = RandomAccess.GetLength(handle);
                    if (size > SessionLimit || size > remaining) throw new InvalidDataException("Session limit exceeded.");
                    remaining -= (int)size;
                    if (path == destination && current == identity && size == branch.Bytes.Length) found = true;
                }
                if (!found) throw new InvalidDataException("Continuation unavailable.");
            }
            catch
            {
                // Withdraw only the unchanged continuation. Preserve any intervening edits.
                using var handle = SingleLinkFile.Open(destination, FileShare.Read | FileShare.Delete, out var current);
                if (identity == current && RandomAccess.GetLength(handle) == branch.Bytes.Length)
                {
                    using var stream = new FileStream(handle, FileAccess.Read);
                    var contents = new byte[branch.Bytes.Length];
                    stream.ReadExactly(contents);
                    if (branch.Bytes.Span.SequenceEqual(contents)) File.Delete(destination);
                }
                throw;
            }
        }
    }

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
        var remaining = ScanLimit - reservedBytes;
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
