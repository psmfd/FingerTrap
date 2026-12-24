// Offline integration fixture for psmfd/pi #86. All inputs are synthetic.
// Selection comes from the test launch, independently of the pipe.
import assert from "node:assert/strict";
import { pathToFileURL } from "node:url";

const [source, profileId, sessionId] = process.argv.slice(2);
const { createManagedHistoryReceiver } = await import(pathToFileURL(source));
const receive = createManagedHistoryReceiver({
    profileId, runtimeId: "pi-1", workspace: process.env.FT_TEST_WORKSPACE, sessionId,
});
const input = Buffer.alloc(65536 + 8 * 1024 * 1024);
let size = 0;
let offset = 0;
let frame;
for await (const chunk of process.stdin) {
    assert.ok(size + chunk.length <= input.length);
    chunk.copy(input, size);
    size += chunk.length;
    if (!frame) {
        const newline = input.subarray(0, size).indexOf(10);
        if (newline < 0) continue;
        frame = JSON.parse(input.toString("utf8", 0, newline));
        offset = newline + 1;
    }
    if (size - offset < frame.receipt.length) continue;
    const history = receive(frame.receipt, input.subarray(offset, size));
    // Fail before returning a receipt. Never substitute the parsed context for
    // the managed session or print transcript excerpts on inspection failure.
    try {
        const expected = history.context().messages;
        const messages = await history.inspectSession(process.env.FT_TEST_APPLICATION_ROOT);
        assert.deepEqual(messages, expected);
        const content = [profileId + " café"];
        if (sessionId !== "s-42") content.push("next");
        if (process.env.FT_TEST_COMPLETE_TURN) content.push([{ type: "text", text: "answer café" }]);
        assert.deepEqual(messages.map(message => message.content), content);
        assert.deepEqual(history.pendingEntries(), []);
    } catch {
        process.exitCode = 1;
        break;
    }
    const reply = { nonce: frame.nonce, receipt: history.receipt };
    if (sessionId === "s-42") {
        history.appendUserText("next");
        const [proposal] = history.pendingEntries();
        assert.equal(proposal.parentId, "one");
        reply.proposal = proposal;
    }
    process.stdout.write(JSON.stringify(reply));
    break;
}
