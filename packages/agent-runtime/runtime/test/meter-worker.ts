import assert from "node:assert/strict";
import { join } from "node:path";
import { registerTokenMeter } from "../../extensions/token-meter/index.ts";
import { registerCacheMeter } from "../../extensions/cache-meter/index.ts";
import { childMeterByteLimit, restoreChildMeters } from "../child-meters.ts";
import { resolveRuntimeProfile } from "../profile.ts";

const [app, id] = process.argv.slice(2);
const owner = resolveRuntimeProfile({ version: 1, id, runtimeId: "pi-1", credentialRefs: [] }, app);
assert.equal(process.cwd(), join(app, "workspace " + id));
assert.equal(process.env.HOME, owner.homeDir);
assert.equal(process.env.PI_CODING_AGENT_DIR, owner.agentDir);
assert.equal(process.env.PI_CODING_AGENT_SESSION_DIR, owner.sessionsDir);
assert.equal(process.env.FINGERTRAP_PROFILE_ID, owner.id);
assert.equal(process.env.FINGERTRAP_RUNTIME_ID, owner.runtimeId);
for (const key of ["TOKEN_METER_SESSION", "CACHE_METER_CONFIG", "NODE_OPTIONS", "OPENAI_API_KEY"]) {
  assert.equal(process.env[key], undefined);
}
let raw = "";
process.stdin.setEncoding("utf8");
for await (const chunk of process.stdin) {
  raw += String(chunk);
  if (Buffer.byteLength(raw) > childMeterByteLimit) throw new Error("oversized snapshot");
}
const binding = restoreChildMeters(owner, "root", raw);
type Handler = (event: unknown, ctx: unknown) => unknown;
const handlers = new Map<string, Handler[]>();
const api = {
  registerFlag() {}, registerCommand() {}, registerTool() {}, getFlag: () => false,
  on(name: string, handler: Handler) {
    handlers.set(name, [...(handlers.get(name) ?? []), handler]);
  },
};
registerTokenMeter(api as never, binding);
registerCacheMeter(api as never, binding);
const ctx = { hasUI: false, sessionManager: { getSessionId: () => "child" } };
for (const start of handlers.get("session_start") ?? []) await start({}, ctx);
const message = { role: "assistant", model: "fixture", provider: "fixture", usage: { input: 1, output: 1 } };
for (const end of handlers.get("message_end") ?? []) await end({ message }, ctx);
