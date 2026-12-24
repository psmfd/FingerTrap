// Test-only managed launcher. The fixture supplies the trusted receiver source.
import { randomUUID } from "node:crypto";
import { createInterface } from "node:readline";
import { pathToFileURL } from "node:url";
import { resolve } from "node:path";

const { createManagedHistoryReceiver } = await import(pathToFileURL(source));
const root = resolve(process.env.HOME, "../../..");
const profileId = process.env.FINGERTRAP_PROFILE_ID;
const runtimeId = process.env.FINGERTRAP_RUNTIME_ID;
let reader;
let generation;

console.log(JSON.stringify({ type: "hello", piVersion: "fixture", protocol: 1, capabilities: [] }));
try {
    for await (const line of createInterface({ input: process.stdin })) {
        const command = JSON.parse(line);
        const { type, id } = command;
        const response = { type: "response", command: type, id };
        if (!generation && (type === "turn" || type === "bind")) {
            generation = command.generation;
            const bytes = Buffer.from(command.frame, "base64");
            const split = bytes.indexOf(10);
            const { nonce, receipt } = JSON.parse(bytes.subarray(0, split).toString("utf8"));
            const receive = createManagedHistoryReceiver({
                profileId, runtimeId, workspace: process.cwd(), sessionId: command.sessionId,
            });
            const history = receive(receipt, bytes.subarray(split + 1));
            const data = { nonce, receipt: history.receipt };
            if (type === "turn") {
                const turn = await history.runOfflineTurn(root);
                const text = turn.at(-2)?.content[0]?.text;
                if (turn.at(-2)?.role !== "user" || text !== "Offline turn" ||
                    turn.at(-1)?.role !== "assistant" || turn.at(-1)?.content[0]?.text !== "Offline reply" ||
                    history.pendingEntries().length !== 0) throw new Error();
                history.appendUserText(text);
                const [user] = history.pendingEntries();
                data.proposal = user;
                if (command.complete) {
                    const message = turn.at(-1);
                    data.proposal = [user, {
                        type: "message", id: randomUUID(), parentId: user.id,
                        timestamp: new Date(message.timestamp).toISOString(), message,
                    }];
                    console.log(JSON.stringify({ type: "message_start",
                        message: { role: "user", content: "retired marker", timestamp: 1 } }));
                }
            } else {
                reader = await history.openReadOnlySession(root);
            }
            console.log(JSON.stringify({ ...response, success: true, data }));
        } else if (generation && generation === command.generation && type === "crash") {
            process.kill(process.pid, "SIGKILL");
        } else if (reader && generation === command.generation && type === "get_messages") {
            const { data } = reader.dispatch({ type, id });
            console.log(JSON.stringify({ ...response, success: true, data: { ...data, generation } }));
        } else {
            console.log(JSON.stringify({ ...response, success: false, error: "Invalid pane binding" }));
        }
    }
} catch {
    process.stdin.destroy();
    process.exitCode = 1;
} finally {
    reader?.dispose();
}
