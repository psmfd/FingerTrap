using System.Text.Json;

namespace FingerTrap.Sidecar.Sessions;

// The trusted caller retains this ID across retries, independently of Pi and the transfer nonce.
internal sealed record ContinuationIntent(Guid SessionId, string UserText, AssistantTarget? Assistant = null);
internal sealed record AssistantTarget(string Provider, string Model);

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

        // The host opts into a complete turn. Never downgrade a missing reply
        // to a user-only save or accept a reply on the legacy path.
        JsonElement? assistant = null;
        string? assistantId = null;
        if (intent.Assistant is { } target)
        {
            if (proposal.ValueKind != JsonValueKind.Array || proposal.GetArrayLength() != 2)
                throw new InvalidDataException();
            assistant = ValidateAssistant(proposal[1], proposal[0].GetProperty("id").GetString(), target);
            assistantId = assistant.Value.GetProperty("id").GetString();
            proposal = proposal[0];
        }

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
            if (string.IsNullOrEmpty(leaf) || leaf == id || leaf == assistantId) throw new InvalidDataException();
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
        var response = assistant is { } entryToSave ? JsonSerializer.SerializeToUtf8Bytes(entryToSave) : null;
        var separator = snapshot[^1] == '\n' ? 0 : 1;
        var length = header.Length + 1 + snapshot.Length - start + separator + row.Length + 1
            + (response is null ? 0 : response.Length + 1);
        if (length > ProfileFiles.SessionLimit) throw new InvalidDataException();
        using var output = new MemoryStream(length);
        output.Write(header);
        output.WriteByte((byte)'\n');
        output.Write(snapshot.AsSpan(start));
        if (separator != 0) output.WriteByte((byte)'\n');
        output.Write(row);
        output.WriteByte((byte)'\n');
        if (response is not null)
        {
            output.Write(response);
            output.WriteByte((byte)'\n');
        }
        result.Bytes = output.GetBuffer().AsMemory(0, length);
        return result;
    }

    // Accept only completed plain-text replies. Rebuild the supported shape
    // so tool payloads, diagnostics and extra metadata cannot slip through.
    private static JsonElement ValidateAssistant(JsonElement row, string? parentId, AssistantTarget target)
    {
        var id = row.GetProperty("id").GetString();
        var timestamp = row.GetProperty("timestamp");
        var message = row.GetProperty("message");
        var milliseconds = message.GetProperty("timestamp").GetInt64();
        var api = message.GetProperty("api").GetString();
        if (string.IsNullOrWhiteSpace(id) || id == parentId || !timestamp.TryGetDateTimeOffset(out _)
            || milliseconds < 0 || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            || string.IsNullOrWhiteSpace(api) || string.IsNullOrWhiteSpace(target.Provider)
            || string.IsNullOrWhiteSpace(target.Model)) throw new InvalidDataException();

        var blocks = message.GetProperty("content");
        if (blocks.GetArrayLength() == 0) throw new InvalidDataException();
        var content = blocks.EnumerateArray().Select(block => new
        {
            type = "text", text = block.GetProperty("text").GetString() ?? throw new InvalidDataException(),
        }).ToArray();
        if (content.All(block => string.IsNullOrEmpty(block.text))) throw new InvalidDataException();

        var usage = message.GetProperty("usage");
        var cost = usage.GetProperty("cost");
        long Tokens(string key)
        {
            var value = usage.GetProperty(key).GetInt64();
            return value is >= 0 and <= 9007199254740991 ? value : throw new InvalidDataException();
        }
        decimal Cost(string key)
        {
            var value = cost.GetProperty(key).GetDecimal();
            return value >= 0 ? value : throw new InvalidDataException();
        }
        var expected = JsonSerializer.SerializeToElement(new
        {
            type = "message", id, parentId, timestamp,
            message = new
            {
                role = "assistant", content, api, provider = target.Provider, model = target.Model,
                stopReason = "stop", timestamp = milliseconds, thinkingLevel = "off",
                usage = new
                {
                    input = Tokens("input"), output = Tokens("output"), cacheRead = Tokens("cacheRead"),
                    cacheWrite = Tokens("cacheWrite"), totalTokens = Tokens("totalTokens"),
                    cost = new
                    {
                        input = Cost("input"), output = Cost("output"), cacheRead = Cost("cacheRead"),
                        cacheWrite = Cost("cacheWrite"), total = Cost("total"),
                    },
                },
            },
        });
        if (!JsonElement.DeepEquals(expected, row)) throw new InvalidDataException();
        return expected;
    }
}
