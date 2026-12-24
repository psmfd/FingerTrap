// Keyless test child. One independently selected scope per private pipe.
// The host waits for the receipt and revalidates the source before a read.
import { pathToFileURL } from "node:url";
import { once } from "node:events";

const [source, profileId, sessionId] = process.argv.slice(2);
const { createManagedHistoryReceiver } = await import(pathToFileURL(source));
const receive = createManagedHistoryReceiver({
    profileId, runtimeId: "pi-1", workspace: process.env.FT_TEST_WORKSPACE, sessionId,
});

async function send(value) {
    if (!process.stdout.write(JSON.stringify(value) + "\n")) await once(process.stdout, "drain");
}

let history;
let reader;
try {
    let input = Buffer.alloc(65536 + 8 * 1024 * 1024);
    let used = 0;
    let offset = 0;
    let frame;
    for await (const chunk of process.stdin) {
        if (used + chunk.length > input.length) throw new Error();
        chunk.copy(input, used);
        used += chunk.length;
        if (!reader) {
            if (!frame) {
                const lf = input.subarray(0, used).indexOf(10);
                if (lf < 0 && used < 65536) continue;
                if (lf < 0 || lf >= 65536) throw new Error();
                frame = JSON.parse(input.toString("utf8", 0, lf));
                offset = lf + 1;
            }
            if (used - offset < frame.receipt.length) continue;
            history = receive(frame.receipt, input.subarray(offset, used));
            reader = await history.openReadOnlySession(process.env.FT_TEST_APPLICATION_ROOT);
            input = Buffer.alloc(1024);
            used = 0;
            await send({ nonce: frame.nonce, receipt: history.receipt });
            continue;
        }
        // The host issues exactly one outstanding, correlated command.
        const lf = input.subarray(0, used).indexOf(10);
        if (lf < 0) continue;
        if (lf !== used - 1) throw new Error();
        const command = JSON.parse(input.toString("utf8", 0, lf));
        used = 0;
        // Fixture-only checkpoint. Appending closes the read-only session.
        // Keep the pending entry private until the parent kills this process.
        if (command.type === "stage_test_turn") {
            if (history.pendingEntries().length !== 0) throw new Error();
            history.appendUserText(command.content);
            const pending = history.pendingEntries();
            if (pending.length !== 1 || pending[0].message.content !== command.content) throw new Error();
            await send({ type: "staged", id: command.id });
            continue;
        }
        await send(reader.dispatch(command));
    }
    if (!reader || used !== 0) throw new Error();
} catch {
    // Never send an acknowledgement or transcript diagnostics on failure.
    process.exitCode = 1;
} finally {
    reader?.dispose();
}
