using System.Text;
using System.Text.Json;

namespace FingerTrap.Sidecar.Sessions;

/// <summary>
/// One bounded snapshot for a trusted receiver. The receiver must verify the
/// length and digest before using any bytes. Never reopen the source file.
/// </summary>
internal sealed class ManagedSessionHistory(string profileId, string runtimeId, string workspace,
    string sessionId, string digest, byte[] bytes)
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
        var payload = Interlocked.Exchange(ref _pending, null)
            ?? throw new InvalidOperationException("History transfer already attempted. Refresh sessions.");
        return destination.WriteAsync(payload.AsMemory(), token);
    }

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
