using System.Text.Json.Nodes;
using FingerTrap.Sidecar.Sessions;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed partial class ManagedSessionBrowserTests
{
    private static JsonArray TurnProposal()
    {
        return JsonNode.Parse("""
            [
              {"type":"message","id":"two","parentId":"one","timestamp":"2026-01-01T00:00:01Z",
               "message":{"role":"user","content":"next","timestamp":2}},
              {"type":"message","id":"three","parentId":"two","timestamp":"2026-01-01T00:00:02Z",
               "message":{"role":"assistant","content":[{"type":"text","text":"answer café"}],
                 "api":"faux","provider":"faux","model":"faux-1","stopReason":"stop","timestamp":3,
                 "thinkingLevel":"off","usage":{"input":1,"output":2,"cacheRead":0,"cacheWrite":0,"totalTokens":3,
                   "cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0,"total":0}}}}
            ]
            """)!.AsArray();
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("wrong-model")]
    [InlineData("tool")]
    [InlineData("error")]
    [InlineData("wrong-parent")]
    [InlineData("duplicate")]
    [InlineData("ancestor")]
    [InlineData("negative")]
    [InlineData("unexpected")]
    [InlineData("user-only")]
    [InlineData("tamper")]
    public async Task CompleteTurn_RequiresExactlyOneLinkedPair(string scenario)
    {
        var (browser, file) = Create("alpha");
        File.AppendAllText(file, "\n" + """
            {"type":"message","id":"one","parentId":null,"timestamp":"2026-01-01T00:00:00Z","message":{"role":"user","content":"first","timestamp":1}}
            """);
        var original = File.ReadAllBytes(file);
        var profile = Profile("alpha");
        var reference = Assert.Single((await browser.ListAsync(Token)).Sessions).SessionRef!;
        var history = await browser.TakeHistoryAsync(reference, Token);
        var proposal = TurnProposal();
        var assistant = proposal[1]!;
        var message = assistant["message"]!;
        switch (scenario)
        {
            case "missing": proposal.RemoveAt(1); break;
            case "extra": proposal.Add(assistant.DeepClone()); break;
            case "wrong-model": message["model"] = "other"; break;
            case "tool": message["content"]![0]!["type"] = "toolCall"; break;
            case "error": message["stopReason"] = "error"; break;
            case "wrong-parent": assistant["parentId"] = "one"; break;
            case "duplicate": assistant["id"] = "two"; break;
            case "ancestor": assistant["id"] = "one"; break;
            case "negative": message["usage"]!["input"] = -1; break;
            case "unexpected": message["errorMessage"] = "private"; break;
        }
        var intent = new ContinuationIntent(Guid.NewGuid(), "next",
            scenario == "user-only" ? null : new AssistantTarget("faux", "faux-1"));
        using var reply = new MemoryStream();
        using var request = new ReceiptPipe(reply, header => header[..^1] + ",\"proposal\":" + proposal.ToJsonString() + "}");
        var transfer = history.TransferAsync(request, reply, Token, intent);
        if (scenario is "complete" or "tamper")
        {
            var pending = await transfer;
            if (scenario == "tamper")
            {
                File.AppendAllText(file, "\n");
                await Assert.ThrowsAsync<InvalidOperationException>(() => pending.SaveContinuationAsync(Token));
            }
            else
            {
                var id = await pending.SaveContinuationAsync(Token);
                await Assert.ThrowsAsync<InvalidOperationException>(() => pending.SaveContinuationAsync(Token));
                var restart = new ManagedSessionBrowser(new ProfileDiscovery(profile, _app));
                var receipt = Assert.IsType<ContinuationRecovery>(await restart.RecoverAsync(Token));
                Assert.True(receipt.Published);
                Assert.Equal(id, receipt.Record.SessionId.ToString("D"));
                var path = Assert.Single(Directory.GetFiles(profile.SessionsDir, "*.ft-continuation"));
                var lines = File.ReadAllLines(path);
                Assert.Equal(4, lines.Length);
                Assert.Equal(File.ReadAllLines(file)[1], lines[1]);
                Assert.True(JsonNode.DeepEquals(proposal[0], JsonNode.Parse(lines[2])));
                Assert.True(JsonNode.DeepEquals(assistant, JsonNode.Parse(lines[3])));
                await restart.AcknowledgeAsync(receipt, Token);
                Assert.Null(await restart.RecoverAsync(Token));
                Assert.Equal(original, File.ReadAllBytes(file));
                return;
            }
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => transfer);
        }
        Assert.Null(await browser.RecoverAsync(Token));
        Assert.Empty(Directory.GetFiles(profile.SessionsDir, "*.ft-continuation"));
    }
}
