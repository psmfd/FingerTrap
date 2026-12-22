using System.Text.Json;

namespace FingerTrap.Sidecar.Sessions;

// The trusted caller retains this ID across retries, independently of Pi and the transfer nonce.
internal sealed record ContinuationIntent(Guid SessionId, string UserText);

/// <summary>One standalone branch of a verified Pi text history. Never a path supplied by Pi.</summary>
internal sealed class SessionContinuation
{
    private SessionContinuation(Guid sessionId) => Id = sessionId.ToString("D");

    internal string Id { get; }
    internal ReadOnlyMemory<byte> Bytes { get; private set; }

    internal static SessionContinuation Create(byte[] snapshot, string workspace, JsonElement proposal,
        ContinuationIntent intent, CancellationToken token)
    {
        var start = Array.IndexOf(snapshot, (byte)'\n') + 1;
        if (start == 0 || intent.SessionId == Guid.Empty || string.IsNullOrWhiteSpace(intent.UserText)) throw new InvalidDataException();

        // Pi #85 restores the last entry as the leaf. Preserve the original entries byte-for-byte.
        var id = proposal.GetProperty("id").GetString();
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException();
        string? leaf = null;
        var offset = start;
        while (offset < snapshot.Length)
        {
            token.ThrowIfCancellationRequested();
            var end = Array.IndexOf(snapshot, (byte)'\n', offset);
            if (end < 0) end = snapshot.Length;
            using var entry = JsonDocument.Parse(snapshot.AsMemory(offset, end - offset));
            leaf = entry.RootElement.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(leaf) || leaf == id) throw new InvalidDataException();
            offset = end + 1;
        }

        var timestamp = proposal.GetProperty("timestamp");
        var milliseconds = proposal.GetProperty("message").GetProperty("timestamp").GetInt64();
        if (leaf is null || !timestamp.TryGetDateTimeOffset(out _) || milliseconds < 0
            || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) throw new InvalidDataException();

        var expected = JsonSerializer.SerializeToElement(new
        {
            type = "message", id, parentId = leaf, timestamp,
            message = new { role = "user", content = intent.UserText, timestamp = milliseconds },
        });
        if (!JsonElement.DeepEquals(expected, proposal)) throw new InvalidDataException();

        var result = new SessionContinuation(intent.SessionId);
        var header = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "session", version = 3, id = result.Id, cwd = workspace, timestamp = DateTimeOffset.UtcNow,
        });
        var row = JsonSerializer.SerializeToUtf8Bytes(expected);
        var separator = snapshot[^1] == '\n' ? 0 : 1;
        var length = header.Length + 1 + snapshot.Length - start + separator + row.Length + 1;
        if (length > ProfileFiles.SessionLimit) throw new InvalidDataException();
        using var output = new MemoryStream(length);
        output.Write(header);
        output.WriteByte((byte)'\n');
        output.Write(snapshot.AsSpan(start));
        if (separator != 0) output.WriteByte((byte)'\n');
        output.Write(row);
        output.WriteByte((byte)'\n');
        result.Bytes = output.GetBuffer().AsMemory(0, length);
        return result;
    }
}
