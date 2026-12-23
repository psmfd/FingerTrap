using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>
/// One bounded snapshot for a trusted receiver. The receiver must verify the
/// length and digest before using any bytes. Never reopen the source file.
/// </summary>
internal sealed class ManagedSessionHistory(string profileId, string runtimeId, string workspace,
    string sessionId, string digest, byte[] bytes, Func<CancellationToken, Task> checkBase,
    Func<SessionContinuation, CancellationToken, Task> publish)
{
    private byte[]? _pending = bytes;

    public string ProfileId { get; } = profileId;
    public string RuntimeId { get; } = runtimeId;
    public string Workspace { get; } = workspace;
    public string SessionId { get; } = sessionId;
    public string Digest { get; } = digest;
    public int Length { get; } = bytes.Length;

    public ValueTask CopyToAsync(Stream destination, CancellationToken token)
    {
        return destination.WriteAsync(Consume().AsMemory(), token);
    }

    private byte[] Consume() => Interlocked.Exchange(ref _pending, null)
        ?? throw new InvalidOperationException("History transfer already attempted. Refresh sessions.");

    // Dedicated, host-owned pipes. The caller supplies a deadline and owns child cleanup.
    // One JSON line followed by exactly Length bytes. The reply pipe ends after the receipt.
    internal async Task<HistoryPreflight> TransferAsync(Stream request, Stream reply, CancellationToken token,
        ContinuationIntent? intent = null)
    {
        var payload = Consume();
        token.ThrowIfCancellationRequested();
        var frame = new
        {
            nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            receipt = new { ProfileId, RuntimeId, Workspace, SessionId, Digest, Length },
        };
        const int limit = 65536;
        var header = JsonSerializer.SerializeToUtf8Bytes(frame, JsonSerializerOptions.Web);
        if (header.Length >= limit) throw InvalidReceipt();
        await request.WriteAsync(header, token).ConfigureAwait(false);
        await request.WriteAsync("\n"u8.ToArray(), token).ConfigureAwait(false);
        await request.WriteAsync(payload, token).ConfigureAwait(false);
        await request.FlushAsync(token).ConfigureAwait(false);

        var buffer = new byte[limit + 1];
        var count = await reply.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false,
            cancellationToken: token).ConfigureAwait(false);
        if (count > limit) throw InvalidReceipt();
        SessionContinuation? continuation = null;
        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var expected = JsonDocument.Parse(header, options);
            using var actual = JsonDocument.Parse(buffer.AsMemory(0, count), options);
            if (intent is null)
            {
                if (!JsonElement.DeepEquals(expected.RootElement, actual.RootElement)) throw InvalidReceipt();
            }
            else
            {
                var proposal = actual.RootElement.GetProperty("proposal");
                var envelope = JsonSerializer.SerializeToElement(new { frame.nonce, frame.receipt, proposal },
                    JsonSerializerOptions.Web);
                if (!JsonElement.DeepEquals(envelope, actual.RootElement)) throw InvalidReceipt();
                continuation = SessionContinuation.Create(payload, Workspace, proposal, intent, token);
            }
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or InvalidDataException)
        {
            throw InvalidReceipt();
        }

        await checkBase(token).ConfigureAwait(false);
        return new HistoryPreflight(checkBase, continuation, publish);
    }

    private static InvalidOperationException InvalidReceipt() =>
        new("Managed history acknowledgement unavailable. Refresh sessions.");

    // SessionStore already checked the v3 header and workspace. Require one
    // UTF-8 JSON object per line with exactly one leading session header.
    internal static bool IsFramed(byte[] payload, CancellationToken token)
    {
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(payload);
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            var offset = 0;
            while (offset < payload.Length)
            {
                token.ThrowIfCancellationRequested();
                var newline = Array.IndexOf(payload, (byte)'\n', offset);
                var end = newline < 0 ? payload.Length : newline;
                using var doc = JsonDocument.Parse(payload.AsMemory(offset, end - offset), options);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                    || type.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(type.GetString())
                    || type.ValueEquals("session") != (offset == 0)) return false;
                offset = end + 1;
            }
            return payload.Length > 0;
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return false;
        }
    }
}

// Checking and saving are mutually exclusive. No capability can replace the original.
internal sealed class HistoryPreflight(Func<CancellationToken, Task> checkBase, SessionContinuation? continuation,
    Func<SessionContinuation, CancellationToken, Task> publish)
{
    private int _attempted;

    // The read-only host checks the original selection before each request
    // and again before accepting its response. Binding spends the preflight.
    internal async Task<Func<CancellationToken, Task>> BindReaderAsync(CancellationToken token)
    {
        Consume();
        if (continuation is not null) throw new InvalidOperationException("Cannot bind a proposed change.");
        await checkBase(token).ConfigureAwait(false);
        return checkBase;
    }

    internal Task CheckProposalAsync(CancellationToken token)
    {
        Consume();
        return checkBase(token);
    }

    internal async Task<string> SaveContinuationAsync(CancellationToken token)
    {
        Consume();
        if (continuation is null) throw new InvalidOperationException("Missing history proposal.");
        await publish(continuation, token).ConfigureAwait(false);
        return continuation.Id;
    }

    private void Consume()
    {
        if (Interlocked.Exchange(ref _attempted, 1) != 0)
            throw new InvalidOperationException("History proposal already checked. Refresh sessions.");
    }
}
