using System.Security.Cryptography;
using System.Text.Json;
using FingerTrap.Sidecar.Sessions;
using FingerTrap.Sidecar.Settings;

namespace FingerTrap.Sidecar.Qualification;

/// <summary>One inspection or explicit acknowledgement per test process.</summary>
internal static class Recovery
{
    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length != 4 && args is not [_, _, _, _, "--ack", _])
                throw new ArgumentException("Invalid recovery arguments.", nameof(args));
            if (!Path.IsPathFullyQualified(args[1]) || !Path.IsPathFullyQualified(args[2]))
                throw new ArgumentException("Expected absolute fixture paths.", nameof(args));

            var profile = Selection.Profile(args[1], SettingsLoader.LoadFrom(args[2]).Pi);
            var browser = new ManagedSessionBrowser(new ProfileDiscovery(profile, args[3]));
            var observed = await browser.RecoverAsync(CancellationToken.None).ConfigureAwait(false);
            // Bind the receipt to the attempt, scope, content and observed publication state.
            var receipt = observed is null ? null :
                Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(observed)));
            if (args.Length == 6)
            {
                if (observed is null || args[5] != receipt) throw new InvalidOperationException();
                // Revalidates under the journal lock, including changes since RecoverAsync.
                await browser.AcknowledgeAsync(observed, CancellationToken.None).ConfigureAwait(false);
                Console.WriteLine("""{"status":"acknowledged"}""");
            }
            else
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    status = observed is null ? "none" : observed.Published ? "published" : "unconfirmed",
                    sessionId = observed?.Record.SessionId,
                    receipt,
                }));
            }
            return 0;
        }
        catch (Exception)
        {
            // Fixture paths and history are private, even on malformed input.
            Console.Error.WriteLine("Continuation recovery failed.");
            return 1;
        }
    }
}
