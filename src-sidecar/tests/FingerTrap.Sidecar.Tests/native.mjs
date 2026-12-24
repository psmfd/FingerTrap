// Test-only launcher. The descriptor binds the synthetic snapshot and Pi source.
import { createInterface } from "node:readline";
import { pathToFileURL } from "node:url";
import { resolve } from "node:path";

const { createManagedHistoryReceiver } = await import(pathToFileURL(source));
const root = resolve(process.env.HOME, "../../..");
const selection = {
    profileId: process.env.FINGERTRAP_PROFILE_ID, runtimeId: process.env.FINGERTRAP_RUNTIME_ID,
    workspace: process.cwd(), sessionId: snapshot.sessionId,
};
const { payload, digest, length } = snapshot;
const controller = new AbortController();
const history = createManagedHistoryReceiver(selection)(
    { ...selection, digest, length }, Buffer.from(payload, "base64"), controller.signal);
const send = value => console.log(JSON.stringify(value));
send({ type: "hello", piVersion: "fixture", protocol: 1, capabilities: [] });
let pending;
try {
    for await (const line of createInterface({ input: process.stdin })) {
        const { type, id, message } = JSON.parse(line);
        const response = { type: "response", command: type, id };
        if (type === "get_messages" && !pending) {
            const messages = await history.inspectSession(root);
            send({ ...response, success: true, data: { messages } });
        } else if (type === "prompt" && !pending && message === "Offline turn") {
            // Hold the prompt response until an explicit abort, independent of
            // how quickly the offline model completes its scratch turn.
            const turn = history.runOfflineTurn(root).then(
                messages => messages.at(-1)?.content[0]?.text === "Offline reply",
                () => controller.signal.aborted,
            );
            pending = { response, turn };
            send({ type: "turn_start" });
        } else if (type === "abort" && pending) {
            controller.abort();
            if (!await pending.turn) throw new Error("turn failed before abort");
            // A cancelled receiver must reject even a read and retain no draft.
            const revoked = await history.inspectSession(root).then(() => false, () => true);
            if (!revoked || history.pendingEntries().length !== 0) throw new Error("abort failed");
            send({ ...pending.response, success: false, error: "cancelled" });
            pending = undefined;
            send({ ...response, success: true });
        } else {
            send({ ...response, success: false, error: "unsupported" });
        }
    }
} finally {
    controller.abort();
    await pending?.turn;
}
