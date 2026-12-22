// Offline integration fixture for psmfd/pi #85. All inputs are synthetic.
// Selection comes from the test launch, independently of the pipe.
import assert from "node:assert/strict";
import { pathToFileURL } from "node:url";

const [source, profileId] = process.argv.slice(2);
const { createManagedHistoryReceiver } = await import(pathToFileURL(source));
const receive = createManagedHistoryReceiver({
    profileId, runtimeId: "pi-1", workspace: process.env.FT_TEST_WORKSPACE, sessionId: "s-42",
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
    assert.equal(history.context().messages[0].content, profileId + " café");
    history.appendUserText("next");
    assert.equal(history.pendingEntries()[0].parentId, "one");
    process.stdout.write(JSON.stringify({ nonce: frame.nonce, receipt: history.receipt }));
    break;
}
