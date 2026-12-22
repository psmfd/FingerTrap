using System.Security.Cryptography;
using System.Text.Json;
using FingerTrap.Sidecar.Runtime;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>One unacknowledged publication per profile. The owning host serializes
/// publication and recovery. The record contains no transcript or storage paths.</summary>
internal sealed class ContinuationJournal(ProfileDiscovery discovery)
{
    internal sealed record Entry(int Version, Guid Attempt, Guid SessionId, string Scope, string Digest);

    private const int MaxBytes = 1024;
    private readonly string _path = Path.Combine(discovery.Profile.Root, ".pending-continuation.json");
    private readonly string _scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { discovery.Profile.Root, discovery.Profile.Id, discovery.Profile.RuntimeId, discovery.Workspace })));

    private void CheckRoot()
    {
        var profiles = Path.GetDirectoryName(discovery.Profile.Root)!;
        LaunchPaths.RejectLink(Path.GetDirectoryName(profiles)!);
        LaunchPaths.RejectLink(profiles);
        LaunchPaths.RejectLink(discovery.Profile.Root);
    }

    // Keep the lock file in place so different processes contend on the same file.
    internal FileStream Acquire()
    {
        CheckRoot();
        var path = _path + ".lock";
        if (new FileInfo(path).LinkTarget is not null) throw new InvalidDataException();
        var mode = FileMode.CreateNew;
        if (File.Exists(path))
        {
            using var existing = SingleLinkFile.Open(path, FileShare.ReadWrite, out _);
            if (RandomAccess.GetLength(existing) != 0) throw new InvalidDataException();
            mode = FileMode.Open;
        }
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows() && mode == FileMode.CreateNew)
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    internal void Prepare(SessionContinuation branch)
    {
        CheckRoot();
        var destination = discovery.Files.ContinuationPath(Guid.Parse(branch.Id));
        if (Path.Exists(destination) || new FileInfo(destination).LinkTarget is not null)
            throw new InvalidDataException();
        var entry = new Entry(1, Guid.NewGuid(), Guid.Parse(branch.Id), _scope,
            Convert.ToHexString(SHA256.HashData(branch.Bytes.Span)));
        var temporary = _path + "." + entry.Attempt.ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(temporary, options);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, entry);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: false);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    internal Entry? Read()
    {
        CheckRoot();
        try
        {
            _ = File.GetAttributes(_path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        LaunchPaths.RejectLink(_path);
        using var stream = new FileStream(SingleLinkFile.Open(_path, FileShare.Read, out _), FileAccess.Read);
        var buffer = new byte[MaxBytes + 1];
        var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (count > MaxBytes) throw new InvalidDataException();
        var bytes = buffer.AsSpan(0, count);
        var entry = JsonSerializer.Deserialize<Entry>(bytes);
        if (entry is not { Version: 1, Digest.Length: 64 } || entry.Scope != _scope
            || entry.Attempt == Guid.Empty || entry.SessionId == Guid.Empty
            || !entry.Digest.All(char.IsAsciiHexDigitUpper)
            || !bytes.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(entry)))
            throw new InvalidDataException();
        return entry;
    }

    internal void Complete(Entry observed)
    {
        if (Read() != observed) throw new InvalidDataException();
        File.Delete(_path);
    }
}

internal sealed record ContinuationRecovery(ContinuationJournal.Entry Record, bool Published);
